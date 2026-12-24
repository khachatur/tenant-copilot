# TenantCopilot — Multi-Tenant B2B AI SaaS Starter (.NET 10)

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Microsoft.Extensions.AI](https://img.shields.io/badge/Microsoft.Extensions.AI-11.1-0078D4)](https://learn.microsoft.com/en-us/dotnet/ai/microsoft-extensions-ai)
[![Qdrant](https://img.shields.io/badge/Vector%20DB-Qdrant-DC244C)](https://qdrant.tech/)
[![MCP](https://img.shields.io/badge/MCP%20C%23%20SDK-2.5.0-000000)](https://modelcontextprotocol.io/)
[![OpenTelemetry](https://img.shields.io/badge/OpenTelemetry-Aspire%20Dashboard-F5A800)](https://opentelemetry.io/)

![TenantCopilot Multi-Tenant B2B AI SaaS Architecture](assets/tenant-copilot-og.png)

A **production-ready `.NET 10` multi-tenant B2B AI SaaS starter** engineered with clean abstractions, strict security boundaries, automated evaluations, and full observability.

Every workflow demonstrates the core production principle: **probabilistic LLM reasoning wrapped inside deterministic C# contracts, tenant/RBAC security boundaries, Human-in-the-Loop (HITL) controls, automated evals, and full OpenTelemetry observability**.

---

## Architecture

```mermaid
flowchart TB
    subgraph Clients["Clients & AI Hosts"]
        HTTP["REST / SSE Client\n(X-Tenant-Id / X-User-Id / X-User-Roles)"]
        MCPHOST["Claude Desktop / Cursor / IDE\n(MCP stdio JSON-RPC)"]
    end

    subgraph Api["TenantCopilot.Api (.NET 10 Minimal API)"]
        MW["Tenant Context Middleware\n(AsyncLocal<TenantContext>)"]
        TRIAGE["TriageService\n(Structured Output + Guardrails)"]
        RAG["RagService\n(Hybrid RAG + RRF + Citations)"]
        AGENT["SupportAgentService\n(Bounded Tool Loop + HITL)"]
    end

    subgraph Mcp["TenantCopilot.McpServer (Official C# SDK)"]
        MCPSRV["8 Tools • 3 Resources • 2 Prompts\n(Server-Pinned Identity, Logs -> stderr)"]
    end

    subgraph Safety["Safety, Security & Evaluation Layer"]
        GUARD["PromptInjectionGuard\n(Input Block • Chunk Sanitize • Output Redact)"]
        RBAC["Fail-Closed Multi-Tenant RBAC\n(Read • Overwrite • Delete • Approve)"]
        HITL["HITL Approval Store\n(Atomic Transitions • Four-Eyes Policy)"]
    end

    subgraph AI["Microsoft.Extensions.AI Pipeline"]
        PIPE["UseLogging -> UsageMeteringChatClient -> FailoverChatClient"]
        PROV["Mock | Gemini (OpenAI-compat) | OpenAI | Ollama"]
        EMB["UsageMeteringEmbeddingGenerator\n(Mock Hash | Gemini | OpenAI | Ollama)"]
    end

    subgraph Data["Storage & Observability"]
        VEC["InMemory / Qdrant Vector Store\n(Cosine + Okapi BM25 + Payload Indexes)"]
        OTEL["OpenTelemetry (ActivitySource + Meter)\n-> Aspire Dashboard (OTLP)"]
    end

    HTTP --> MW
    MW --> TRIAGE & RAG & AGENT
    MCPHOST --> MCPSRV
    MCPSRV --> RAG & AGENT & HITL
    TRIAGE & RAG & AGENT --> GUARD
    RAG --> RBAC --> VEC
    RAG --> EMB --> VEC
    AGENT --> RBAC & HITL
    TRIAGE & RAG & AGENT --> PIPE --> PROV
    PIPE & EMB & GUARD & AGENT --> OTEL
```

---

## Security & Governance Invariants

| Invariant | How It Is Enforced |
| --- | --- |
| **Strict Tenant Isolation** | `tenantId` is NEVER accepted from LLM tool arguments or request bodies; it flows strictly from server-side `ITenantContextAccessor` / `McpTenantContextScope`. |
| **Fail-Closed RBAC** | Vector search, scroll, overwrite, delete, and HITL approvals reject empty roles and unauthorized callers (`403 Forbidden`), with cross-tenant existence hidden (`404 Not Found`). |
| **Deterministic vs. Probabilistic Seam** | Structured triage enforces C# post-LLM rules (low confidence, `Critical`, `Security`, `GDPR`, refunds `>= $500`, prompt-injection escalation). |
| **Defense-in-Depth Prompt Guardrails** | Direct prompt injections are blocked with **0 LLM calls**; indirect injections inside retrieved chunks are redacted line-by-line; secret token patterns are redacted in output. |
| **Human-in-the-Loop (HITL)** | High-value refunds (`>= $500`) and API key revocations pause atomically for authorized reviewers; per-entity locks prevent double refunds or replay (`409 Conflict`). |
| **Cost Optimization** | Content-hash document fingerprinting skips unchanged re-embeddings (`Skipped = true`); Zero-Context Fast Path skips the LLM when no authorized chunks exist. |

---

## Quick Start (Zero API Key Needed)

By default `appsettings.json` runs completely locally with zero external keys (`Mock` LLM, `Mock` feature-hashing embeddings, `InMemory` vector store with identical tenant/RBAC semantics as Qdrant):

```powershell
dotnet run --project src/TenantCopilot.Api
```

Explore every scenario in [TenantCopilot.Api.http](src/TenantCopilot.Api/TenantCopilot.Api.http) or run the entire test & AI eval suite:

```powershell
dotnet test
```

---

## Automated AI Evals (`xUnit` + Golden Dataset)

[AiEvalSuiteTests.cs](tests/TenantCopilot.Tests/Evals/AiEvalSuiteTests.cs) runs deterministic, CI-friendly quality gates against [golden-dataset.json](tests/TenantCopilot.Tests/Evals/golden-dataset.json):

- **Triage Eval:** Classification accuracy and 100% escalation recall on `Security`, `Critical`, `GDPR`, high-value refund, low-confidence, and prompt-injection cases.
- **Hybrid RAG Eval:** `Recall@K`, `Precision@K`, `MRR`, groundedness score, citation validity, hallucination detection (`$amount`, `INV-*`, `ERR_*`, `key-*`), and **zero RBAC / cross-tenant leaks**.
- **Prompt-Injection Red-Team Eval:** 100% block rate on direct/delimiter/RBAC override attacks with 0% false positives on benign enterprise prompts.
- **Evaluator Self-Test:** Verifies `RagEvaluators.EvaluateGroundedness` penalizes fabricated figures (`$99,000`) and out-of-range `[9]` citations.

---

## OpenTelemetry + Aspire Dashboard

Start the local Aspire Dashboard (traces, metrics, structured logs):

```powershell
./scripts/start-observability.ps1
```

- **Dashboard UI:** `http://localhost:18888`
- **OTLP gRPC endpoint:** `http://localhost:4317`

Emitted `TenantCopilot.AI` signals:
- **Spans:** `triage.classify`, `rag.query`, `rag.query.stream`, `agent.run` (with `tenant.id`, `gen_ai.*`, `guardrail.*` tags)
- **Metrics:** `tenantcopilot.ai.calls`, `tenantcopilot.ai.tokens`, `tenantcopilot.ai.cost_usd`, `tenantcopilot.ai.latency_ms`, `tenantcopilot.rag.queries`, `tenantcopilot.agent.tool_calls`, `tenantcopilot.guardrail.blocks`

---

## API Surface

| Domain | Method | Path | Purpose |
| --- | --- | --- | --- |
| **Health** | `GET` | `/health` | Active AI, RAG, Agent, Guardrail & OpenTelemetry config |
| **Triage** | `POST` | `/api/triage` | Structured JSON triage + deterministic guardrails |
| **Chat** | `POST` | `/api/chat/stream` | Streaming chat over Server-Sent Events (SSE) |
| **RAG** | `POST` | `/api/rag/documents` | Ingest/update document (SHA-256 skip, `403` RBAC write check) |
| **RAG** | `POST` | `/api/rag/documents/batch` | Batch ingest with per-item error isolation |
| **RAG** | `POST` | `/api/rag/documents/upload` | Multipart upload (`.md`, `.txt`, `.json`, `.csv`, max 2 MB) |
| **RAG** | `GET` | `/api/rag/documents` | List authorized documents for tenant + roles |
| **RAG** | `DELETE` | `/api/rag/documents/{id}` | RBAC-protected tenant-scoped delete (`403` if unauthorized) |
| **RAG** | `POST` | `/api/rag/search` | Hybrid search (Cosine + BM25 + RRF + `sourcePrefix`) |
| **RAG** | `POST` | `/api/rag/query` | Grounded RAG answer with verified `[n]` citations |
| **RAG** | `POST` | `/api/rag/query/stream` | Streaming RAG SSE (`metadata`, `delta`, `done`) |
| **Agent** | `POST` | `/api/agent/run` | Bounded multi-step tool-calling agent + HITL pauses |
| **Agent** | `GET` | `/api/agent/approvals` | Tenant-scoped HITL approval queue |
| **Agent** | `POST` | `/api/agent/approvals/{id}/approve` | Atomic RBAC-checked execution (`403`/`404`/`409`) |
| **Agent** | `POST` | `/api/agent/approvals/{id}/reject` | Atomic RBAC-checked rejection (zero side effects) |
| **Agent** | `GET` | `/api/agent/invoices/{id}` | Tenant-scoped invoice status & refundable balance |
| **Agent** | `GET` | `/api/agent/api-keys` | Tenant API keys (`security` or `admin` role required) |
| **Guardrails** | `POST` | `/api/guardrails/inspect` | Test user input or retrieved chunk injection guard |
| **Metering** | `GET` | `/api/usage/{tenantId}` | Token counts, latency & estimated USD cost per tenant |

---

## Standalone C# MCP Server (`ModelContextProtocol` 2.5.0)

`src/TenantCopilot.McpServer` exposes TenantCopilot over `stdio` JSON-RPC with logs routed strictly to `stderr`:
- **8 Tools:** `search_knowledge_base`, `query_knowledge_base`, `get_invoice_status`, `request_refund`, `request_api_key_revocation`, `list_pending_approvals`, `decide_approval`, `get_tenant_usage`
- **3 Resources:** `tenantcopilot://tenant/profile`, `tenantcopilot://tenant/documents`, `tenantcopilot://tenant/approvals/pending`
- **2 Prompts:** `triage_support_ticket`, `investigate_refund_request`
- **Client Config Example:** [claude_desktop_config.json](samples/mcp/claude_desktop_config.json)

```powershell
dotnet run --project src/TenantCopilot.McpServer
```

---

## Switching Providers & Live Qdrant (No Code Changes)

### Live Qdrant Verification (Docker)
```powershell
./scripts/verify-qdrant.ps1
```
Configure `Rag:VectorStore:Provider = "Qdrant"` (`http://localhost:6333`). On startup `QdrantVectorStore` creates the collection (`Cosine`) and payload indexes (`tenant_id`, `allowed_roles`, `document_id`, `tags`, `content`).

### Real LLM & Embedding Providers
Set via `dotnet user-secrets` in `src/TenantCopilot.Api` or `appsettings.Local.json`:
- **Gemini:** `Ai:Primary:Provider = "Gemini"`, `Model = "gemini-2.5-flash"`, `Endpoint = "https://generativelanguage.googleapis.com/v1beta/openai/"`, `ApiKey = "..."`
- **OpenAI:** `Ai:Primary:Provider = "OpenAI"`, `Model = "gpt-4o-mini"`, `ApiKey = "..."`
- **Ollama:** `docker compose --profile local-llm up -d`, `Ai:Primary:Provider = "Ollama"`, `Model = "llama3.2"`, `Endpoint = "http://localhost:11434"`
- **Embeddings:** `Rag:Embeddings:Provider` supports `Mock`, `Gemini` (`text-embedding-004`), `OpenAI` (`text-embedding-3-small`), and `Ollama` (`nomic-embed-text`).

---

## Core Capabilities

- **LLM Pipeline & Resilience:** `Microsoft.Extensions.AI` middleware stack (`UseLogging` → `UsageMeteringChatClient` → `FailoverChatClient`) with structured JSON outputs, SSE streaming, per-tenant token/cost metering, and pluggable providers (`Mock`, `Gemini`, `OpenAI`, `Ollama`).
- **Multi-Tenant Hybrid RAG + RBAC:** `IEmbeddingGenerator` with metering, markdown-aware chunking, content-hash idempotent ingestion (skipping unchanged re-embeddings), batch and multipart file upload (`.md`, `.txt`, `.json`, `.csv`), Okapi BM25 + Cosine + weighted RRF, context-window budget packing, fail-closed `tenant_id` / `allowed_roles` pre-filters (`InMemory` & `Qdrant`), RBAC write/delete protection, and streaming grounded answers with verified `[n]` citations.
- **Tool-Calling Agent & HITL:** Bounded multi-step tool loop via `AIFunctionFactory` (without exposing `tenantId` to the LLM), deterministic RBAC and business-rule validation before side effects, Human-in-the-Loop approval queues for high-value refunds (`>= $500`) and API key revocations, atomic per-entity locks, and optional four-eyes enforcement.
- **Standalone C# MCP Server:** Official `ModelContextProtocol` 2.5.0 server over `stdio` JSON-RPC exposing 8 tools, 3 resources, and 2 prompts with server-pinned tenant/RBAC identity and all logs routed strictly to `stderr`.
- **Guardrails & Automated AI Evals:** Direct prompt-injection blocking (0 LLM calls), indirect RAG chunk sanitization, output secret redaction, deterministic post-LLM triage guardrails (`Security`, `Critical`, `GDPR`, high-value refunds, low confidence), and CI-friendly `xUnit` eval gates over `golden-dataset.json`.
- **Observability:** OpenTelemetry tracing, metrics, and structured logs (`TenantCopilot.AI` `ActivitySource` and `Meter`) wired via OTLP to the Aspire Dashboard.

---

## Solution Structure

```text
TenantCopilot.slnx
├── src/
│   ├── TenantCopilot.Core/       # AI pipeline, RAG, RBAC, Guardrails, Agent, HITL, Evals, Telemetry
│   ├── TenantCopilot.Api/        # .NET 10 Minimal API (REST, SSE streaming, OpenTelemetry)
│   └── TenantCopilot.McpServer/  # Standalone C# MCP server (stdio JSON-RPC, stderr logging)
├── tests/
│   └── TenantCopilot.Tests/      # Unit, integration, MCP JSON-RPC, live Qdrant & xUnit AI eval tests
├── samples/
│   ├── kb/                       # Sample tenant knowledge base markdown documents
│   └── mcp/                      # Sample MCP client configuration (claude_desktop_config.json)
├── scripts/
│   ├── verify-qdrant.ps1         # Start Qdrant via Docker and run opt-in live integration tests
│   └── start-observability.ps1   # Start Aspire Dashboard (OTLP UI)
└── docker-compose.yml            # Qdrant, Aspire Dashboard, and optional local Ollama profile
```
