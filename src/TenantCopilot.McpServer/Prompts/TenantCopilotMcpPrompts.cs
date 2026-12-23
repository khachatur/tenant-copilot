using System.ComponentModel;
using ModelContextProtocol.Server;
using TenantCopilot.Core.Prompts;

namespace TenantCopilot.McpServer.Prompts;

[McpServerPromptType]
public static class TenantCopilotMcpPrompts
{
    [McpServerPrompt(Name = "triage_support_ticket")]
    [Description("Structured enterprise support triage prompt with prompt-injection delimiters.")]
    public static string TriageSupportTicket(
        [Description("Raw customer support message to triage.")] string ticketMessage) =>
        $"{PromptRegistry.TriageSystemPrompt}\n\n{PromptRegistry.WrapUserInput(ticketMessage)}";

    [McpServerPrompt(Name = "investigate_refund_request")]
    [Description("Guided multi-step prompt for safely verifying an invoice, checking refund policy, and respecting HITL approval rules.")]
    public static string InvestigateRefundRequest(
        [Description("Invoice identifier such as INV-4421.")] string invoiceId,
        [Description("Customer explanation for requesting the refund.")] string customerReason) =>
        $"""
        You are handling a refund investigation for invoice {invoiceId.Trim()}.
        Follow these mandatory steps:
        1. Call `get_invoice_status` for `{invoiceId.Trim()}` to verify payment and remaining refundable balance.
        2. Call `search_knowledge_base` for the tenant's refund approval policy.
        3. Only call `request_refund` if the request matches policy. If the tool returns `pending_human_approval`,
           do NOT claim the refund completed — report the `approvalId` and required approver roles clearly.

        {PromptRegistry.WrapUserInput(customerReason)}
        """;
}
