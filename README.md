# TenantCopilot — Multi-Tenant B2B AI SaaS Starter (.NET 10)

A production-oriented `.NET 10` AI engineering starter built as both a **Senior .NET AI Engineer portfolio showcase** and the reusable technical foundation for a **multi-tenant B2B AI SaaS**.

## Architecture (Day 1 + Day 2)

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
    └─ Day 2: RagService (Multi-Tenant Hybrid RAG + RBAC)
         ├─ MarkdownAwareTextChunker (headings, overlap, deterministic point IDs)
         ├─ IEmbeddingGenerator Pipeline (UsageMeteringEmbeddingGenerator -> Mock | Gemini | OpenAI | Ollama)
         ├─ IVectorStore (InMemory | Qdrant HTTP REST API)
         │    └─ Mandatory Pre-Filters: tenant_id + fail-closed allowed_roles (+ tags/document_id)
         ├─ Parallel Dense (Cosine) + Lexical (Okapi BM25) Retrieval
         ├─ Weighted Reciprocal Rank Fusion (RRF) + Noise Filtering
         ├─ Deterministic Zero-Context Fast Path (0 LLM calls when unauthorized/no match)
         └─ Grounded Generation with <retrieved_context> & Verified [n] Citations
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

Every Day 1 and Day 2 endpoint works out-of-the-box:

```powershell
dotnet run --project src/TenantCopilot.Api
```

Then run requests from `src/TenantCopilot.Api/TenantCopilot.Api.http` or execute:

```powershell
dotnet test
```

## Day 2 Configuration: Qdrant & Real Embeddings

### Start Qdrant Locally via Docker Compose
```powershell
docker compose up -d qdrant
```

Switch `Rag:VectorStore:Provider` to `"Qdrant"` in `appsettings.Local.json` or via `dotnet user-secrets`:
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
- [x] **Day 2:** Multi-Tenant Hybrid RAG + Qdrant + RBAC (`IEmbeddingGenerator` metering, markdown-aware chunking, Okapi BM25 + Cosine + weighted RRF, fail-closed tenant/role pre-filters, zero-context fast path, verified `[n]` citations)
- [ ] **Day 3:** RAG ingestion enhancements, live Qdrant verification & retrieval tuning
- [ ] **Day 4–5:** Agents, Tool Calling & custom C# MCP Server (`ModelContextProtocol` SDK, HITL)
- [ ] **Day 6:** Automated AI Evals (`xUnit` + golden dataset), prompt-injection guardrails, OpenTelemetry + Aspire Dashboard
- [ ] **Day 7:** Production README + Senior `.NET AI` System Design & Mock Interview
