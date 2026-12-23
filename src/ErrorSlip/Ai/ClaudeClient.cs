using System.Text.Json;
using Anthropic;
using Anthropic.Foundry;
using Anthropic.Helpers;
using Anthropic.Models.Beta.Messages;
using ErrorSlip.Core;

namespace ErrorSlip.Ai;

internal sealed record AiReply(string Json, long InputTokens, long OutputTokens, string Model);

internal interface IAiClient
{
    Task<AiReply> AnalyseAsync(string system, string user, CancellationToken ct);
}

internal enum Provider { Anthropic, Foundry }

/// <summary>Claude through the official SDK, on the Anthropic API or Microsoft Foundry.</summary>
internal sealed class ClaudeClient(IAnthropicClient client, Provider provider, string model) : IAiClient
{
    /// <summary>Foundry deployments hosted on Azure do not offer Opus 5.6.</summary>
    public static string DefaultModel(Provider provider) => provider == Provider.Foundry ? "claude-opus-5-5" : "claude-opus-5-6";

    public const int MaxTokens = 16000;

    public static ClaudeClient Create(Provider provider, string model, Func<string, string?> env)
    {
        IAnthropicClient client;
        switch (provider)
        {
            case Provider.Foundry:
                var resource = env("ANTHROPIC_FOUNDRY_RESOURCE") is { Length: > 0 } r
                    ? r
                    : throw new ErrorSlipException("set ANTHROPIC_FOUNDRY_RESOURCE to your Microsoft Foundry resource name.");
                IAnthropicFoundryCredentials credentials = env("ANTHROPIC_FOUNDRY_API_KEY") is { Length: > 0 } key
                    ? new AnthropicFoundryApiKeyCredentials(key, resource)
                    : new AnthropicFoundryIdentityTokenCredentials(new Azure.Identity.DefaultAzureCredential(), resource,
                        ["https://cognitiveservices.azure.com/.default"]);
                client = new AnthropicFoundryClient(credentials) { Handlers = [Fallbacks()] };
                break;

            default:
                client = new AnthropicClient();
                break;
        }
        return new ClaudeClient(client, provider, model);

        BetaRefusalFallbackHandler Fallbacks() => new() { Fallbacks = [new("claude-opus-4-8")] };
    }

    public async Task<AiReply> AnalyseAsync(string system, string user, CancellationToken ct)
    {
        var request = new MessageCreateParams
        {
            Model = model,
            MaxTokens = MaxTokens,
            System = system,
            Messages = [new BetaUserMessageParam { Content = user }],
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Medium,
                Format = new BetaJsonOutputFormat { Schema = Schema() },
            },
        };
        // Foundry gets refusal fallback from the SDK handler set on the client.
        if (provider == Provider.Anthropic)
            request = request with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };

        var response = await client.Beta.Messages.Create(request, ct);

        var stop = response.StopReason?.Raw();
        if (stop != "end_turn")
            throw new ErrorSlipException(stop switch
            {
                "refusal" => "the model declined to analyse this change.",
                "max_tokens" => "the reply was cut short. Try a smaller change.",
                _ => $"the model stopped unexpectedly ({stop}).",
            });

        string? json = null;
        foreach (var block in response.Content)
            if (block.TryPickText(out var text)) json = text.Text;

        return new AiReply(json ?? throw new ErrorSlipException("the model returned no text."),
            response.Usage.InputTokens, response.Usage.OutputTokens, model);
    }

    private static Dictionary<string, JsonElement> Schema()
    {
        static object Text(string description) => new { type = "string", description };
        var item = new
        {
            type = "object",
            properties = new
            {
                type = new Dictionary<string, object> { ["type"] = "string", ["enum"] = new[] { "wrong", "missing" } },
                page = Text("Id of the documentation page."),
                docText = Text("For 'wrong': the exact text copied from the page, unique within it. Empty for 'missing'."),
                replacement = Text("For 'wrong': the corrected text. For 'missing': the suggested addition."),
                evidenceFile = Text("Path of the code file that proves it."),
                evidenceLine = Text("One line from that file, copied exactly. In a diff, an added or removed line."),
                reason = Text("One plain sentence."),
            },
            required = new[] { "type", "page", "docText", "replacement", "evidenceFile", "evidenceLine", "reason" },
            additionalProperties = false,
        };
        return new Dictionary<string, JsonElement>
        {
            ["type"] = JsonSerializer.SerializeToElement("object"),
            ["properties"] = JsonSerializer.SerializeToElement(new { findings = new { type = "array", items = item } }),
            ["required"] = JsonSerializer.SerializeToElement(new[] { "findings" }),
            ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        };
    }
}
