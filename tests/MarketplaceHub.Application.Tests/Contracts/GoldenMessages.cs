using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MarketplaceHub.Application.Tests.Contracts;

// QA-007 (audit 6 Dec 2026): the sentences the owner reads (a job's error summary, an issue's summary, a mapper's refusal,
// a panel notice) are not part of a golden's contract. A golden keeps which message it is as "<message:KEY>"; the text of
// each KEY lives in GoldenMessageTexts and is checked there on every golden run. A wording change touches one line of
// GoldenMessageTexts, no golden file (on 6 Dec a reworded notice broke Validate's PostgreSQL lane through a golden).
//
// A text is replaced when its object carries the code that names it: ErrorCode for ErrorSummary and ErrorMessage,
// LastErrorCode for LastErrorSummary, Code for Summary and Message, ClientKey (a notice) for Title, Message and the
// "message"/"title" inside its Payload. KEY is the code, with "#n" when one code has several texts. A code with no entry
// keeps its text in the golden (a marketplace's own data); "golden: ..." is GoldenMarketplace's scripted error and stays.
// A code that has entries but a text matching none fails the run with what to change.
internal static partial class GoldenMessages
{
    private static readonly (string Code, string[] Texts)[] Rules =
    [
        ("ErrorCode", ["ErrorSummary", "ErrorMessage"]),
        ("LastErrorCode", ["LastErrorSummary"]),
        ("Code", ["Summary", "Message"]),
        ("ClientKey", ["Title", "Message"])
    ];

    public static string Token(string key) => $"<message:{key}>";

    // Replaces the message texts in node (in place) and returns what did not match the catalogue.
    public static IReadOnlyList<string> Tokenize(JsonNode? node, IReadOnlyDictionary<string, string> catalogue)
    {
        var problems = new List<string>();
        Visit(node, catalogue, problems);
        return problems;
    }

    // The keys of one code: "CODE" and "CODE#n".
    public static IEnumerable<string> KeysOf(string code, IReadOnlyDictionary<string, string> catalogue) =>
        catalogue.Keys.Where(key => key == code
            || (key.Length > code.Length + 1 && key.StartsWith(code + "#", StringComparison.Ordinal) && key[(code.Length + 1)..].All(char.IsAsciiDigit)));

    private static void Visit(JsonNode? node, IReadOnlyDictionary<string, string> catalogue, List<string> problems)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (codeProperty, textProperties) in Rules)
                {
                    if (obj[codeProperty] is not JsonValue codeValue || !codeValue.TryGetValue<string>(out var code)) continue;
                    foreach (var textProperty in textProperties)
                        if (obj[textProperty] is JsonValue textValue && textValue.TryGetValue<string>(out var text)
                            && Resolve(code, text, $"{textProperty} of {codeProperty} \"{code}\"", catalogue, problems) is { } key)
                            obj[textProperty] = Token(key);
                    if (codeProperty == "ClientKey" && obj["Payload"] is JsonValue payloadValue && payloadValue.TryGetValue<string>(out var payload))
                        obj["Payload"] = PayloadPattern().Replace(payload, match =>
                        {
                            var text = JsonSerializer.Deserialize<string>($"\"{match.Groups["value"].Value}\"")!;
                            return Resolve(code, text, $"Payload.{match.Groups["name"].Value} of ClientKey \"{code}\"", catalogue, problems) is { } key
                                ? $"\"{match.Groups["name"].Value}\":\"{Token(key)}\""
                                : match.Value;
                        });
                }
                foreach (var child in obj.Select(pair => pair.Value).ToList()) Visit(child, catalogue, problems);
                break;
            case JsonArray array:
                foreach (var child in array.ToList()) Visit(child, catalogue, problems);
                break;
        }
    }

    private static string? Resolve(string code, string text, string where, IReadOnlyDictionary<string, string> catalogue, List<string> problems)
    {
        if (text.StartsWith("golden: ", StringComparison.Ordinal) || text.StartsWith("<message:", StringComparison.Ordinal)) return null;
        var keys = KeysOf(code, catalogue).ToList();
        if (keys.Count == 0) return null;
        var key = keys.FirstOrDefault(candidate => string.Equals(catalogue[candidate], text, StringComparison.Ordinal));
        if (key is null)
            problems.Add($"{where}: \"{text}\" is none of its texts in GoldenMessageTexts ({string.Join(", ", keys.Order(StringComparer.Ordinal))}). A reworded message: change its entry there. A new one: add \"{code}#{keys.Count + 1}\". The golden file stays as it is.");
        return key;
    }

    [GeneratedRegex("\"(?<name>message|title)\":\"(?<value>(?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex PayloadPattern();
}
