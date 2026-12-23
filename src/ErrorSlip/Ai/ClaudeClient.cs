using System.Text.Json;
using Anthropic;
using Anthropic.Bedrock;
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

internal enum Provider { Anthropic, Bedrock, Foundry }

/// <summary>Claude through the official SDK, on the Anthropic API, Amazon Bedrock or Microsoft Foundry.</summary>
internal sealed class ClaudeClient(IAnthropicClient client, Provider provider, string model) : IAiClient
{
    public const string DefaultModel = "claude-opus-5-6";
    public const int MaxTokens = 16000;

    public static string ModelId(Provider provider, string model) =>
        provider == Provider.Bedrock && !model.Contains("anthropic.", StringComparison.Ordinal) ? "global.anthropic." + model : model;

    private static string FallbackModel(Provider provider) => ModelId(provider, "claude-opus-4-8");

    public static async Task<ClaudeClient> CreateAsync(Provider provider, string model, Func<string, string?> env)
    {
        var id = ModelId(provider, model);
        IAnthropicClient client;
        switch (provider)
        {
            case Provider.Bedrock:
                // The normal AWS credential chain: an IAM role in CI, a profile locally.
                var aws = await AnthropicBedrockCredentialsHelper.FromEnv()
                          ?? throw new ErrorSlipException("no AWS credentials or region found. Set AWS_REGION and sign in with an IAM role or profile.");
                client = new AnthropicBedrockClient(aws) { Handlers = [Fallbacks()] };
                break;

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
        return new ClaudeClient(client, provider, id);

        BetaRefusalFallbackHandler Fallbacks() => new() { Fallbacks = [new(FallbackModel(provider))] };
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
        // The other platforms get refusal fallback from the SDK handler set on the client.
        if (provider == Provider.Anthropic)
            request = request with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };

        var response = await client.Beta.Messages.Create(request, ct);

        var stop = response.StopReason?.Raw();
        if (stop != "end_turn")
            throw new ErrorSlipException(stop switch
            {
                "refusal" => "the model declined to analyse this change.",
                "max_tokens" => "the reply was cut short. Try a smaller pull request.",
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
                readmeText = Text("For 'wrong': the exact text copied from the README, unique within it. Empty for 'missing'."),
                replacement = Text("For 'wrong': the corrected text. For 'missing': the suggested addition."),
                evidenceFile = Text("Path of the changed file that proves it."),
                evidenceLine = Text("One added or removed line from that file's diff, copied exactly."),
                reason = Text("One plain sentence."),
            },
            required = new[] { "type", "readmeText", "replacement", "evidenceFile", "evidenceLine", "reason" },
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
