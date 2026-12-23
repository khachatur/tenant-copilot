using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using TenantCopilot.Core;
using TenantCopilot.Core.Agents;
using TenantCopilot.Core.Guardrails;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Observability;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Rag;
using TenantCopilot.Core.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddTenantCopilotAi(builder.Configuration);
builder.Services.AddTenantCopilotRag(builder.Configuration);
builder.Services.AddTenantCopilotAgents(builder.Configuration);

var observability = builder.Configuration
    .GetSection(ObservabilityOptions.SectionName)
    .Get<ObservabilityOptions>() ?? new ObservabilityOptions();

if (observability.Enabled)
{
    var serviceName = string.IsNullOrWhiteSpace(observability.ServiceName)
        ? "TenantCopilot.Api"
        : observability.ServiceName;

    Uri? otlpUri = !string.IsNullOrWhiteSpace(observability.OtlpEndpoint) &&
                   Uri.TryCreate(observability.OtlpEndpoint, UriKind.Absolute, out var parsedUri)
        ? parsedUri
        : null;

    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService(serviceName))
        .WithTracing(tracing =>
        {
            tracing
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddSource(TenantCopilotTelemetry.ActivitySourceName);

            if (otlpUri is not null)
            {
                tracing.AddOtlpExporter(opt => opt.Endpoint = otlpUri);
            }
        })
        .WithMetrics(metrics =>
        {
            metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddMeter(TenantCopilotTelemetry.MeterName);

            if (otlpUri is not null)
            {
                metrics.AddOtlpExporter(opt => opt.Endpoint = otlpUri);
            }
        });

    builder.Logging.AddOpenTelemetry(logging =>
    {
        logging.IncludeScopes = true;
        logging.IncludeFormattedMessage = true;
        if (otlpUri is not null)
        {
            logging.AddOtlpExporter(opt => opt.Endpoint = otlpUri);
        }
    });
}

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Multi-tenant context middleware: tags every downstream LLM call with the active tenant.
app.Use(async (context, next) =>
{
    var accessor = context.RequestServices.GetRequiredService<ITenantContextAccessor>();
    var tenantId = context.Request.Headers["X-Tenant-Id"].FirstOrDefault()?.Trim();
    if (string.IsNullOrWhiteSpace(tenantId))
    {
        tenantId = "demo-tenant";
    }

    var userId = context.Request.Headers["X-User-Id"].FirstOrDefault()?.Trim();
    if (string.IsNullOrWhiteSpace(userId))
    {
        userId = "demo-user";
    }

    var rolesHeader = context.Request.Headers["X-User-Roles"].FirstOrDefault();
    var roles = string.IsNullOrWhiteSpace(rolesHeader)
        ? ["user"]
        : rolesHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    accessor.Current = new TenantContext(tenantId, userId, roles);
    try
    {
        await next();
    }
    finally
    {
        accessor.Current = null;
    }
});

app.MapGet("/health", (
    IOptions<AiProviderOptions> aiOptions,
    IOptions<RagOptions> ragOptions,
    IOptions<AgentOptions> agentOptions,
    IOptions<GuardrailOptions> guardrailOptions,
    IOptions<ObservabilityOptions> observabilityOptions) =>
{
    var opts = aiOptions.Value;
    var rag = ragOptions.Value;
    var agent = agentOptions.Value;
    var guardrails = guardrailOptions.Value;
    var obs = observabilityOptions.Value;
    return Results.Ok(new
    {
        status = "healthy",
        timestampUtc = DateTimeOffset.UtcNow,
        primaryProvider = opts.Primary.Provider,
        primaryModel = opts.Primary.Model,
        fallbackProvider = opts.Fallback?.Provider,
        fallbackModel = opts.Fallback?.Model,
        lowConfidenceThreshold = opts.LowConfidenceThreshold,
        vectorStoreProvider = rag.VectorStore.Provider,
        embeddingProvider = rag.Embeddings.Provider,
        embeddingModel = rag.Embeddings.Model,
        agentMaxIterations = agent.MaxToolIterations,
        hitlRefundThresholdUsd = agent.HitlRefundThresholdUsd,
        guardrailsEnabled = guardrails.Enabled,
        observabilityEnabled = obs.Enabled,
        activitySource = TenantCopilotTelemetry.ActivitySourceName
    });
});

app.MapPost("/api/triage", async (
    TriageRequest request,
    TriageService triageService,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Message))
    {
        return Results.BadRequest(new { error = "Message is required." });
    }

    var result = await triageService.TriageAsync(request.Message, ct);
    return Results.Ok(result);
});

app.MapPost("/api/chat/stream", async (
    ChatRequest request,
    ChatStreamService chatService,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Message))
    {
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        await httpContext.Response.WriteAsJsonAsync(new { error = "Message is required." }, ct);
        return;
    }

    httpContext.Response.ContentType = "text/event-stream; charset=utf-8";
    httpContext.Response.Headers.CacheControl = "no-cache";
    httpContext.Response.Headers.Connection = "keep-alive";

    await foreach (var chunk in chatService.StreamReplyAsync(request.Message, ct))
    {
        var payload = JsonSerializer.Serialize(new { delta = chunk });
        await httpContext.Response.WriteAsync($"data: {payload}\n\n", ct);
        await httpContext.Response.Body.FlushAsync(ct);
    }

    await httpContext.Response.WriteAsync("event: done\ndata: {}\n\n", ct);
    await httpContext.Response.Body.FlushAsync(ct);
});

app.MapPost("/api/rag/documents", async (
    IngestDocumentRequest request,
    RagService ragService,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Content))
    {
        return Results.BadRequest(new { error = "Title and Content are required." });
    }

    try
    {
        var result = await ragService.IngestAsync(request, ct);
        return Results.Ok(result);
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
    }
});

app.MapPost("/api/rag/documents/batch", async (
    BatchIngestRequest request,
    RagService ragService,
    CancellationToken ct) =>
{
    if (request.Documents is null || request.Documents.Count == 0)
    {
        return Results.BadRequest(new { error = "Documents collection must not be empty." });
    }

    try
    {
        var result = await ragService.IngestBatchAsync(request, ct);
        return Results.Ok(result);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/rag/documents/upload", async (
    IFormFile file,
    [FromForm] string? title,
    [FromForm] string? documentId,
    [FromForm] string? allowedRoles,
    [FromForm] string? tags,
    [FromForm] string? source,
    IOptions<RagOptions> ragOptions,
    RagService ragService,
    CancellationToken ct) =>
{
    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "A non-empty file is required." });
    }

    var maxBytes = ragOptions.Value.Ingestion.MaxUploadBytes;
    if (file.Length > maxBytes)
    {
        return Results.BadRequest(new { error = $"File size exceeds maximum allowed limit ({maxBytes} bytes)." });
    }

    var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
    string[] allowedExtensions = [".md", ".txt", ".json", ".csv"];
    if (!allowedExtensions.Contains(extension, StringComparer.Ordinal))
    {
        return Results.BadRequest(new { error = $"Unsupported file extension '{extension}'. Allowed: .md, .txt, .json, .csv." });
    }

    using var reader = new StreamReader(file.OpenReadStream());
    var content = await reader.ReadToEndAsync(ct);
    if (string.IsNullOrWhiteSpace(content))
    {
        return Results.BadRequest(new { error = "Uploaded file is empty." });
    }

    var parsedRoles = string.IsNullOrWhiteSpace(allowedRoles)
        ? null
        : allowedRoles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var parsedTags = string.IsNullOrWhiteSpace(tags)
        ? null
        : tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    var effectiveTitle = string.IsNullOrWhiteSpace(title)
        ? Path.GetFileNameWithoutExtension(file.FileName)
        : title.Trim();
    var effectiveSource = string.IsNullOrWhiteSpace(source)
        ? file.FileName
        : source.Trim();

    try
    {
        var result = await ragService.IngestAsync(
            new IngestDocumentRequest(
                Title: effectiveTitle,
                Content: content,
                DocumentId: documentId,
                AllowedRoles: parsedRoles,
                Source: effectiveSource,
                Tags: parsedTags),
            ct);
        return Results.Ok(result);
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
    }
}).DisableAntiforgery();

app.MapGet("/api/rag/documents", async (
    RagService ragService,
    CancellationToken ct) =>
{
    var docs = await ragService.ListDocumentsAsync(ct);
    return Results.Ok(docs);
});

app.MapDelete("/api/rag/documents/{documentId}", async (
    string documentId,
    RagService ragService,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(documentId))
    {
        return Results.BadRequest(new { error = "documentId is required." });
    }

    try
    {
        await ragService.DeleteDocumentAsync(documentId, ct);
        return Results.NoContent();
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
    }
});

app.MapPost("/api/rag/search", async (
    RagSearchRequest request,
    RagService ragService,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Query))
    {
        return Results.BadRequest(new { error = "Query is required." });
    }

    var result = await ragService.SearchAsync(request, ct);
    return Results.Ok(result);
});

app.MapPost("/api/rag/query", async (
    RagQueryRequest request,
    RagService ragService,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Question))
    {
        return Results.BadRequest(new { error = "Question is required." });
    }

    var result = await ragService.QueryAsync(request, ct);
    return Results.Ok(result);
});

app.MapPost("/api/rag/query/stream", async (
    RagQueryRequest request,
    RagService ragService,
    HttpContext httpContext,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Question))
    {
        httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
        await httpContext.Response.WriteAsJsonAsync(new { error = "Question is required." }, ct);
        return;
    }

    httpContext.Response.ContentType = "text/event-stream; charset=utf-8";
    httpContext.Response.Headers.CacheControl = "no-cache";
    httpContext.Response.Headers.Connection = "keep-alive";

    await foreach (var evt in ragService.StreamQueryAsync(request, ct))
    {
        if (evt.EventType == "metadata")
        {
            var metaJson = JsonSerializer.Serialize(new
            {
                grounded = evt.Grounded,
                retrievedChunks = evt.RetrievedChunks,
                citations = evt.Citations,
                promptVersion = evt.PromptVersion,
                tenantId = evt.TenantId,
                effectiveRoles = evt.EffectiveRoles
            });
            await httpContext.Response.WriteAsync($"event: metadata\ndata: {metaJson}\n\n", ct);
        }
        else if (evt.EventType == "delta")
        {
            var deltaJson = JsonSerializer.Serialize(new { delta = evt.Delta });
            await httpContext.Response.WriteAsync($"data: {deltaJson}\n\n", ct);
        }
        else if (evt.EventType == "done")
        {
            var doneJson = JsonSerializer.Serialize(new
            {
                grounded = evt.Grounded,
                citationIndicesUsed = evt.CitationIndicesUsed,
                modelUsed = evt.ModelUsed,
                usedFallback = evt.UsedFallback,
                latencyMs = evt.LatencyMs
            });
            await httpContext.Response.WriteAsync($"event: done\ndata: {doneJson}\n\n", ct);
        }

        await httpContext.Response.Body.FlushAsync(ct);
    }
});

app.MapPost("/api/agent/run", async (
    AgentRunRequest request,
    SupportAgentService agentService,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Message))
    {
        return Results.BadRequest(new { error = "Message is required." });
    }

    var result = await agentService.RunAsync(request, ct);
    return Results.Ok(result);
});

app.MapGet("/api/agent/approvals", (
    string? status,
    SupportAgentService agentService) =>
{
    ApprovalStatus? parsedStatus = null;
    if (!string.IsNullOrWhiteSpace(status))
    {
        if (!Enum.TryParse<ApprovalStatus>(status.Trim(), ignoreCase: true, out var parsed))
        {
            return Results.BadRequest(new { error = $"Invalid status '{status}'. Allowed: Pending, Approved, Rejected, Expired." });
        }

        parsedStatus = parsed;
    }

    return Results.Ok(agentService.ListApprovals(parsedStatus));
});

app.MapPost("/api/agent/approvals/{approvalId}/approve", async (
    string approvalId,
    ApprovalDecisionRequest? request,
    SupportAgentService agentService,
    CancellationToken ct) =>
{
    try
    {
        var result = await agentService.ApproveAsync(approvalId, request?.Comment, ct);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
});

app.MapPost("/api/agent/approvals/{approvalId}/reject", async (
    string approvalId,
    ApprovalDecisionRequest? request,
    SupportAgentService agentService,
    CancellationToken ct) =>
{
    try
    {
        var result = await agentService.RejectAsync(approvalId, request?.Comment, ct);
        return Results.Ok(result);
    }
    catch (KeyNotFoundException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
});

app.MapGet("/api/agent/invoices/{invoiceId}", (
    string invoiceId,
    ITenantContextAccessor tenantAccessor,
    ITenantOperationsStore operationsStore) =>
{
    var tenantId = tenantAccessor.Current?.TenantId ?? "demo-tenant";
    var invoice = operationsStore.GetInvoice(tenantId, invoiceId);
    return invoice is null
        ? Results.NotFound(new { error = $"Invoice '{invoiceId}' was not found for this tenant." })
        : Results.Ok(invoice);
});

app.MapGet("/api/agent/api-keys", (
    ITenantContextAccessor tenantAccessor,
    ITenantOperationsStore operationsStore) =>
{
    var tenant = tenantAccessor.Current;
    var roles = RbacPolicy.NormalizeRoles(tenant?.Roles);
    if (!AgentToolCatalog.HasAnyRole(roles, AgentToolCatalog.SecurityApproverRoles))
    {
        return Results.Json(
            new { error = "Viewing API keys requires 'security' or 'admin' role." },
            statusCode: StatusCodes.Status403Forbidden);
    }

    return Results.Ok(operationsStore.ListApiKeys(tenant!.TenantId));
});

app.MapPost("/api/guardrails/inspect", (
    GuardrailInspectRequest request,
    IPromptInjectionGuard promptGuard) =>
{
    if (string.IsNullOrWhiteSpace(request.Text))
    {
        return Results.BadRequest(new { error = "Text is required." });
    }

    var assessment = string.Equals(request.Mode, "chunk", StringComparison.OrdinalIgnoreCase)
        ? promptGuard.SanitizeRetrievedChunk(request.Text)
        : promptGuard.AssessUserInput(request.Text);

    return Results.Ok(assessment);
});

app.MapGet("/api/usage/{tenantId}", (string tenantId, IUsageTracker usageTracker) =>
{
    if (string.IsNullOrWhiteSpace(tenantId))
    {
        return Results.BadRequest(new { error = "tenantId is required." });
    }

    return Results.Ok(usageTracker.GetSummary(tenantId.Trim()));
});

app.Run();

public partial class Program;
