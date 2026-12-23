# TenantCopilot — Multi-Tenant B2B AI SaaS Starter (.NET 10)

A production-oriented `.NET 10` AI engineering starter built as both a **Senior .NET AI Engineer portfolio showcase** and the reusable technical foundation for a **multi-tenant B2B AI SaaS**.

## Architecture (Day 1–4)

```text
HTTP Request (X-Tenant-Id / X-User-Id / X-User-Roles)
    │
    ▼
Tenant Context Middleware (AsyncLocal<TenantContext>)
    │
    ├─ Day 1: TriageService / ChatStreamService
    │    ├─ Versioned Prompts (PromptRegistry) + <user_input> delimiter
    │    ├─ Structured Output: GetResponseAsync<TicketTriageResult>
    │    └─ Deterministic Post-LLM Guardrails (confidence, Critical, Security escalation)
    │
    ├─ Day 2–3: RagService (Multi-Tenant Hybrid RAG + RBAC)
    │    ├─ MarkdownAwareTextChunker (headings, overlap, deterministic point IDs)
    │    ├─ Document Fingerprinting (SHA-256 skip unchanged re-embeddings -> cost optimization)
    │    ├─ RBAC Write/Delete Protection (403 Forbidden for unauthorized roles in same tenant)
    │    ├─ Batch & File Upload Ingestion (.md/.txt/.json/.csv, per-item error isolation)
    │    ├─ IEmbeddingGenerator Pipeline (UsageMeteringEmbeddingGenerator -> Mock | Gemini | OpenAI | Ollama)
    │    ├─ IVectorStore (InMemory | Qdrant HTTP REST API)
    │    │    └─ Mandatory Pre-Filters: tenant_id + fail-closed allowed_roles (+ tags/document_id/sourcePrefix)
    │    ├─ Parallel Dense (Cosine) + Lexical (Okapi BM25) Retrieval
    │    ├─ Weighted Reciprocal Rank Fusion (RRF) + Context-Window Budget Packing
    │    ├─ Deterministic Zero-Context Fast Path (0 LLM calls when unauthorized/no match)
    │    └─ Standard & Streaming (SSE) Grounded Generation with Verified [n] Citations
    │
    ├─ Day 4: SupportAgentService (Tool Calling + Deterministic Validation + HITL)
    │    ├─ Bounded Multi-Step Tool Loop (MaxToolIterations, MaxToolCallsPerTurn)
    │    ├─ AIFunctionFactory Tool Catalog (no tenantId exposed to LLM!)
    │    ├─ Deterministic RBAC & Argument Validation BEFORE every side effect
    │    ├─ Human-in-the-Loop Approval Store (high-value refunds >= $500, API key revocation)
    │    └─ Atomic Per-Entity Locking & Optional Four-Eyes Policy
    │
    └─ Day 5: TenantCopilot.McpServer (Official ModelContextProtocol C# SDK, stdio)
         ├─ 8 MCP Tools (RAG, Invoices, Refunds, Key Revocation, Approvals, Usage)
         ├─ 3 MCP Resources (tenantcopilot://tenant/profile|documents|approvals/pending)
         ├─ 2 MCP Prompts (triage_support_ticket, investigate_refund_request)
         └─ Server-Pinned Tenant/RBAC Identity + Logs Routed Strictly to stderr
    │
    ▼
Microsoft.Extensions.AI Pipeline (ChatClientBuilder)
  ├─ Logging Middleware (UseLogging)
  ├─ UsageMeteringChatClient (tokens, USD cost, latency per tenant)
  ├─ FailoverChatClient (per-call timeout + transparent fallback)
  └─ Provider Adapter: Mock | Gemini (OpenAI-compat) | OpenAI | Ollama
```

## Quick Start (Zero API Key Needed)

By default `appsettings.json` uses:
- `Ai:Primary:Provider = "Mock"` (`DemoChatClient`)
- `Rag:Embeddings:Provider = "Mock"` (`DeterministicHashEmbeddingGenerator`)
- `Rag:VectorStore:Provider = "InMemory"` (same strict tenant + RBAC pre-filtering semantics as Qdrant)

Every Day 1 and Day 2–3 endpoint works out-of-the-box:

```powershell
dotnet run --project src/TenantCopilot.Api
```

Then run requests from `src/TenantCopilot.Api/TenantCopilot.Api.http` or execute:

```powershell
dotnet test
```

## Day 2–3 RAG Endpoints

| Method | Path | Purpose |
| --- | --- | --- |
| `POST` | `/api/rag/documents` | Ingest / update a single document (content-hash skip if unchanged, `403` on unauthorized overwrite) |
| `POST` | `/api/rag/documents/batch` | Batch ingest with per-item error isolation and skipped-count tracking |
| `POST` | `/api/rag/documents/upload` | Multipart file upload (`.md`, `.txt`, `.json`, `.csv`, max 2 MB) |
| `GET` | `/api/rag/documents` | List documents visible to active tenant + roles |
| `DELETE` | `/api/rag/documents/{documentId}` | RBAC-protected tenant-scoped delete (`403` if unauthorized, `204` otherwise) |
| `POST` | `/api/rag/search` | Hybrid search (Cosine + BM25 + RRF) with optional `tags`, `documentId`, `sourcePrefix` filters |
| `POST` | `/api/rag/query` | Grounded RAG answer with verified `[n]` citations |
| `POST` | `/api/rag/query/stream` | Streaming grounded RAG over SSE (`event: metadata`, `data: {"delta":...}`, `event: done`) |

Sample knowledge base documents live in `samples/kb/`.

## Day 4 Agent & Human-in-the-Loop Endpoints

| Method | Path | Purpose |
| --- | --- | --- |
| `POST` | `/api/agent/run` | Run bounded multi-step tool-calling agent with deterministic RBAC & validation |
| `GET` | `/api/agent/approvals` | List HITL approvals for the active tenant (optional `?status=Pending`) |
| `POST` | `/api/agent/approvals/{approvalId}/approve` | RBAC-protected atomic approval execution (`403`/`404`/`409`) |
| `POST` | `/api/agent/approvals/{approvalId}/reject` | RBAC-protected rejection with zero side effects |
| `GET` | `/api/agent/invoices/{invoiceId}` | Fetch tenant-scoped invoice status and refund balance |
| `GET` | `/api/agent/api-keys` | List tenant API keys (`security` or `admin` role required) |

## Day 5 Standalone C# MCP Server (`ModelContextProtocol` SDK)

`src/TenantCopilot.McpServer` exposes TenantCopilot's multi-tenant RAG, RBAC, and HITL engines over the official **Model Context Protocol (`stdio` JSON-RPC)** so Claude Desktop, Cursor, VS Code, or any MCP-compatible host can call them directly.

- **Security:** `tenantId` and `userRoles` are **never** exposed as tool arguments. Identity is pinned server-side via `McpTenant` config or `TENANTCOPILOT_TENANT_ID` / `TENANTCOPILOT_USER_ID` / `TENANTCOPILOT_USER_ROLES`.
- **Logging:** Console logs are routed strictly to `stderr` (`LogToStandardErrorThreshold = LogLevel.Trace`) so `stdout` stays clean JSON-RPC.
- **Sample client config:** [claude_desktop_config.json](samples/mcp/claude_desktop_config.json)

| Type | Identifier | Purpose |
| --- | --- | --- |
| Tool | `search_knowledge_base` | Hybrid vector + BM25 search scoped to active tenant & roles |
| Tool | `query_knowledge_base` | Grounded answer with verified `[n]` citations |
| Tool | `get_invoice_status` | Read tenant-scoped invoice balance and refund status |
| Tool | `request_refund` | RBAC-gated refund (`>= $500` pauses for HITL approval) |
| Tool | `request_api_key_revocation` | RBAC-gated API key revocation (HITL approval required) |
| Tool | `list_pending_approvals` | List tenant-scoped HITL approvals |
| Tool | `decide_approval` | Atomic RBAC-checked approve/reject execution |
| Tool | `get_tenant_usage` | Token usage, latency, and estimated USD cost |
| Resource | `tenantcopilot://tenant/profile` | Server-pinned tenant identity, roles & HITL thresholds |
| Resource | `tenantcopilot://tenant/documents` | Authorized documents visible to active tenant + roles |
| Resource | `tenantcopilot://tenant/approvals/pending` | Pending HITL approval queue |
| Prompt | `triage_support_ticket` | Structured triage prompt with `<user_input>` delimiter |
| Prompt | `investigate_refund_request` | Guided invoice + policy + HITL refund runbook prompt |

Run manually over `stdio`:
```powershell
dotnet run --project src/TenantCopilot.McpServer
```

## Live Qdrant Verification (Docker)

Once Docker Desktop is running, run:

```powershell
./scripts/verify-qdrant.ps1
```

Or manually:

```powershell
docker compose up -d qdrant
$env:RUN_LIVE_QDRANT_TESTS="true"
dotnet test --filter "FullyQualifiedName~QdrantLiveIntegrationTests"
```

To point the API at Qdrant:
```powershell
cd src/TenantCopilot.Api
dotnet user-secrets set "Rag:VectorStore:Provider" "Qdrant"
dotnet user-secrets set "Rag:VectorStore:Endpoint" "http://localhost:6333"
dotnet user-secrets set "Rag:VectorStore:CollectionName" "tenant_copilot_chunks"
```

On first access, `QdrantVectorStore` creates the collection (`Cosine` distance) and payload indexes (`tenant_id`, `allowed_roles`, `document_id`, `tags`, `content`).

### Real Embedding Providers (No Code Changes)
- **Gemini:** `Rag:Embeddings:Provider = "Gemini"`, `Model = "text-embedding-004"`, `Endpoint = "https://generativelanguage.googleapis.com/v1beta/openai/"`, `ApiKey = "YOUR_KEY"`
- **OpenAI:** `Rag:Embeddings:Provider = "OpenAI"`, `Model = "text-embedding-3-small"`, `ApiKey = "YOUR_KEY"`
- **Ollama:** `Rag:Embeddings:Provider = "Ollama"`, `Model = "nomic-embed-text"`, `Endpoint = "http://localhost:11434"`

## Switching LLM Providers (No Code Changes)

### Option A: Google Gemini API (free tier via AI Studio)
```powershell
cd src/TenantCopilot.Api
dotnet user-secrets init
dotnet user-secrets set "Ai:Primary:Provider" "Gemini"
dotnet user-secrets set "Ai:Primary:Model" "gemini-2.5-flash"
dotnet user-secrets set "Ai:Primary:Endpoint" "https://generativelanguage.googleapis.com/v1beta/openai/"
dotnet user-secrets set "Ai:Primary:ApiKey" "YOUR_GEMINI_API_KEY"
dotnet user-secrets set "Ai:Primary:InputCostPer1MTokens" "0.30"
dotnet user-secrets set "Ai:Primary:OutputCostPer1MTokens" "2.50"
```

### Option B: Local Ollama (via Docker)
```powershell
docker compose --profile local-llm up -d
docker exec -it tenantcopilot-ollama ollama pull llama3.2
```
Configure `Ai:Primary:Provider = "Ollama"`, `Ai:Primary:Model = "llama3.2"`, `Ai:Primary:Endpoint = "http://localhost:11434"`.

### Optional Failover (Gemini primary → Ollama or Mock fallback)
Set `Ai:Fallback:Provider`, `Ai:Fallback:Model`, and `Ai:Fallback:Endpoint` via `appsettings.Local.json` or `dotnet user-secrets`.

## 7-Day Sprint Roadmap

- [x] **Day 1:** `Microsoft.Extensions.AI` pipeline (`IChatClient`, `DelegatingChatClient` metering & failover, structured outputs, streaming SSE, deterministic guardrails, xUnit tests)
- [x] **Day 2–3:** Multi-Tenant Hybrid RAG + Qdrant + RBAC (`IEmbeddingGenerator` metering, markdown-aware chunking, Okapi BM25 + Cosine + weighted RRF, fail-closed tenant/role pre-filters, content-hash idempotent ingestion, RBAC write/delete protection, batch/file upload, streaming RAG SSE, live Qdrant opt-in integration suite & sample KB)
- [x] **Day 4:** Agents, Tool Calling, deterministic policy validation & Human-in-the-Loop approval workflow
- [x] **Day 5:** Custom C# MCP Server (`ModelContextProtocol` SDK — tools, resources, prompts over `stdio`, JSON-RPC protocol tests)
- [ ] **Day 6:** Automated AI Evals (`xUnit` + golden dataset), prompt-injection guardrails, OpenTelemetry + Aspire Dashboard
- [ ] **Day 7:** Production README + Senior `.NET AI` System Design & Mock Interview
