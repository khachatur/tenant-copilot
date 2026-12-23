using System.Text.Json;
using Microsoft.Extensions.Options;
using TenantCopilot.Core;
using TenantCopilot.Core.Middleware;
using TenantCopilot.Core.Models;
using TenantCopilot.Core.Options;
using TenantCopilot.Core.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddTenantCopilotAi(builder.Configuration);
builder.Services.AddTenantCopilotRag(builder.Configuration);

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

app.MapGet("/health", (IOptions<AiProviderOptions> aiOptions, IOptions<RagOptions> ragOptions) =>
{
    var opts = aiOptions.Value;
    var rag = ragOptions.Value;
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
        embeddingModel = rag.Embeddings.Model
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

    var result = await ragService.IngestAsync(request, ct);
    return Results.Ok(result);
});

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

    await ragService.DeleteDocumentAsync(documentId, ct);
    return Results.NoContent();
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
