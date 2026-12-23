# API Rate Limit & Quota Runbook

When a tenant exceeds their monthly API quota or per-second burst allocation, the gateway responds with HTTP `429 Too Many Requests` and error code `ERR_QUOTA_429`.

## Immediate Mitigation
1. Verify current consumption on `/api/usage/{tenantId}`.
2. Enable exponential backoff with jitter on the client retry loop.
3. Temporarily raise the tenant burst limit in the admin console if the spike is legitimate.

## Permanent Resolution
Upgrade the tenant subscription tier or optimize batch ingestion using document fingerprinting (`SkipUnchangedDocuments = true`).
