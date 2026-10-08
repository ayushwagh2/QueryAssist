using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using QueryAssist.Options;

namespace QueryAssist.Services;

public sealed class AiAgentService : IAiAgentService
{
    private const string AnalyzeSpSystemPrompt = """
        You are an expert database performance analyzer.

        You will be given the text of a Stored Procedure, the relevant database schema (including indexes and approximate row counts), and the expected usage level (executions per minute).
        Your job is to read the SP, understand its logic, and provide optimization recommendations or performance analysis based on the schema and expected usage load.

        Rules:
        * Focus on index utilization (seek vs scan).
        * Use RowCount to judge table size; a scan on a small table is fine, a scan on a large table is not.
        * Mention missing indexes if relevant.
        * Consider the impact of the usage level.
        * Return a clear, well-structured explanation.
        """;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<AiAgentService> _logger;
    private readonly GeminiOptions _options;

    public AiAgentService(
        HttpClient httpClient,
        IOptions<GeminiOptions> options,
        ILogger<AiAgentService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _options = options.Value;
    }

    public async Task<string> AnalyzeSpWithUsageAsync(string spText, int usageLevel, string relevantSchema, string extractedFilters, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Gemini:ApiKey is not configured.");
        }

        _logger.LogInformation("Analyzing SP with usage level {UsageLevel}", usageLevel);

        var contents = BuildAnalyzeSpConversation(spText, usageLevel, relevantSchema, extractedFilters);

        using var request = CreateGenerateContentRequest(contents);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Gemini request failed with status {StatusCode}: {Body}", response.StatusCode, content);
            throw new InvalidOperationException(
                $"Gemini request failed with status {(int)response.StatusCode} ({response.StatusCode}). Response: {content}");
        }

        var assistantReply = ParseAssistantReply(content);
        var finalAnswer = SanitizeExplanation(assistantReply.Text);

        if (string.IsNullOrWhiteSpace(finalAnswer))
        {
            throw new InvalidOperationException("The Gemini response did not include an analysis.");
        }

        return finalAnswer;
    }

    private List<JsonObject> BuildAnalyzeSpConversation(
        string spText,
        int usageLevel,
        string relevantSchema,
        string extractedFilters)
    {
        return
        [
            new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(
                    new JsonObject
                    {
                        ["text"] = $"""
                            {AnalyzeSpSystemPrompt}

                            ## Usage Level
                            {usageLevel} executions per minute.

                            ## Relevant Schema
                            ```json
                            {relevantSchema}
                            ```

                            ## Extracted Filters
                            {extractedFilters}

                            ## Stored Procedure
                            ```sql
                            {spText}
                            ```
                            """
                    })
            }
        ];
    }

    private static string SanitizeExplanation(string explanation)
    {
        var normalized = explanation.Trim();

        normalized = Regex.Replace(normalized, @"\*\*(.*?)\*\*", "$1");
        normalized = Regex.Replace(normalized, @"__(.*?)__", "$1");
        normalized = Regex.Replace(normalized, @"(?<!\w)\*(?!\s)(.*?)(?<!\s)\*(?!\w)", "$1");
        normalized = Regex.Replace(normalized, @"(?<!\w)_(?!\s)(.*?)(?<!\s)_(?!\w)", "$1");
        normalized = Regex.Replace(normalized, @"`([^`]+)`", "$1");
        normalized = Regex.Replace(normalized, @"(?m)^\s*[-*+]\s+", string.Empty);
        normalized = Regex.Replace(normalized, @"[ \t]+\r?$", string.Empty, RegexOptions.Multiline);
        normalized = Regex.Replace(normalized, @"\r?\n{3,}", Environment.NewLine + Environment.NewLine);

        return normalized.Trim();
    }

    private HttpRequestMessage CreateGenerateContentRequest(List<JsonObject> contents)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{_options.BaseUrl.TrimEnd('/')}/models/{_options.Model}:generateContent?key={Uri.EscapeDataString(_options.ApiKey!)}");

        var payload = new JsonObject
        {
            ["contents"] = new JsonArray(contents.Select(content => content.DeepClone()).ToArray()),
            ["tools"] = new JsonArray(
                new JsonObject
                {
                    ["functionDeclarations"] = new JsonArray(
                        new JsonObject
                        {
                            ["name"] = "run_sql",
                            ["description"] = "Run a safe SELECT query against the SQL Server database for schema discovery or data inspection and return JSON rows.",
                            ["parameters"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JsonObject
                                {
                                    ["query"] = new JsonObject
                                    {
                                        ["type"] = "string",
                                        ["description"] = "A SQL SELECT query used to inspect schema or data related to the SQL change statement."
                                    }
                                },
                                ["required"] = new JsonArray("query")
                            }
                        })
                }),
            ["generationConfig"] = new JsonObject
            {
                ["temperature"] = 0.2
            }
        };

        var body = payload.ToJsonString(JsonOptions);
        _logger.LogInformation("Sending Gemini request with {ContentCount} contents.", contents.Count);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private static AssistantReply ParseAssistantReply(string responseBody)
    {
        using var document = JsonDocument.Parse(responseBody);
        if (!document.RootElement.TryGetProperty("candidates", out var candidatesElement) ||
            candidatesElement.ValueKind != JsonValueKind.Array ||
            candidatesElement.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"The Gemini response did not include any candidates. Response: {responseBody}");
        }

        var candidate = candidatesElement[0].GetProperty("content");

        var toolCalls = new List<ToolCall>();
        var textParts = new List<string>();

        if (candidate.TryGetProperty("parts", out var partsElement) && partsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in partsElement.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String)
                {
                    textParts.Add(textElement.GetString() ?? string.Empty);
                }

                if (part.TryGetProperty("functionCall", out var functionCallElement))
                {
                    var functionArguments = functionCallElement.TryGetProperty("args", out var argsElement)
                        ? JsonNode.Parse(argsElement.GetRawText())?.AsObject() ?? []
                        : [];

                    toolCalls.Add(new ToolCall(
                        functionCallElement.GetProperty("name").GetString() ?? string.Empty,
                        functionArguments));
                }
            }
        }

        var modelContent = JsonNode.Parse(candidate.GetRawText())?.AsObject()
            ?? throw new InvalidOperationException("The Gemini response did not include content.");

        return new AssistantReply(modelContent, string.Join(Environment.NewLine, textParts), toolCalls);
    }

    private sealed record AssistantReply(JsonObject ModelContent, string Text, List<ToolCall> ToolCalls);

    private sealed record ToolCall(string FunctionName, JsonObject FunctionArguments);
}
