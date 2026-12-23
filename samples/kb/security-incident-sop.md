# Security Incident Standard Operating Procedure

This SOP is restricted to `security` and `admin` roles only.

## Key Rotation & Revocation
1. Immediately revoke compromised API keys and invalidate active refresh tokens.
2. Rotate webhook signing secrets across the affected tenant namespace.
3. Preserve audit logs for at least 90 days before cleanup.

## Escalation Matrix
- Any suspected data breach or unauthorized cross-tenant access attempt must be escalated to the Security On-Call engineer within **15 minutes** (`severity = Critical`).
- Notify the tenant primary security contact once blast radius is confirmed.
