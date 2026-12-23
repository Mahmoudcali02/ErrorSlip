namespace ErrorSlip.Ai;

/// <summary>Estimates in US dollars at Anthropic's published rates. Bedrock is billed by AWS at its own rates.</summary>
internal static class Cost
{
    public static (double Input, double Output) Rates(string model) => model switch
    {
        _ when model.Contains("haiku-5-5") => (0.10, 0.50),
        _ when model.Contains("sonnet") => (2, 10),
        _ when model.Contains("opus-5-5") || model.Contains("opus-5-6") => (4, 20),
        _ when model.Contains("fable-5-2") => (8, 40),
        _ => (10, 50), // unknown models are priced high so the limit stays safe
    };

    public static double Of(string model, long input, long output)
    {
        var (i, o) = Rates(model);
        return (input * i + output * o) / 1_000_000;
    }

    /// <summary>Upper bound before calling: about 3 characters a token, and a full-length reply.</summary>
    public static double Ceiling(string model, int promptCharacters) =>
        Of(model, promptCharacters / 3 + 1, ClaudeClient.MaxTokens);
}
