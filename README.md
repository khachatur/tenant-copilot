# TenantCopilot — Multi-Tenant B2B AI SaaS Starter (.NET 10)

A production-oriented `.NET 10` AI engineering starter built as both a **Senior .NET AI Engineer portfolio showcase** and the reusable technical foundation for a **multi-tenant B2B AI SaaS**.

## Architecture (Day 1)

```text
HTTP Request (X-Tenant-Id / X-User-Id / X-User-Roles)
    │
    ▼
Tenant Context Middleware (AsyncLocal<TenantContext>)
    │
    ▼
TriageService / ChatStreamService
  ├─ Versioned Prompts (PromptRegistry) + <user_input> delimiter
  ├─ Structured Output: GetResponseAsync<TicketTriageResult>
  └─ Deterministic Post-LLM Guardrails (confidence, Critical, Security escalation)
    │
    ▼
Microsoft.Extensions.AI Pipeline (ChatClientBuilder)
  ├─ Logging Middleware (UseLogging)
  ├─ UsageMeteringChatClient (tokens, USD cost, latency per tenant)
  ├─ FailoverChatClient (per-call timeout + transparent fallback)
  └─ Provider Adapter: Mock | Gemini (OpenAI-compat) | OpenAI | Ollama
```

## Quick Start (Zero API Key Needed)

By default `appsettings.json` uses `"Provider": "Mock"` (`DemoChatClient`) so every endpoint runs out-of-the-box:

```powershell
dotnet run --project src/TenantCopilot.Api
```

Then test with `src/TenantCopilot.Api/TenantCopilot.Api.http` or:

```powershell
dotnet test
```

## Switching Providers (No Code Changes)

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
- [ ] **Day 2–3:** Multi-Tenant Hybrid RAG + RBAC (`IEmbeddingGenerator`, Qdrant, chunking, metadata/tenant/role filters, citations)
- [ ] **Day 4–5:** Agents, Tool Calling & custom C# MCP Server (`ModelContextProtocol` SDK, HITL)
- [ ] **Day 6:** Automated AI Evals (`xUnit` + golden dataset), prompt-injection guardrails, OpenTelemetry + Aspire Dashboard
- [ ] **Day 7:** Production README + Senior `.NET AI` System Design & Mock Interview
