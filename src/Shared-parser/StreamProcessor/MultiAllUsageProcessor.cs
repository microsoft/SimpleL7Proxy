
using System.Text.Json.Nodes;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace SimpleL7Proxy.StreamProcessor
{
    /// <summary>
    /// Stream processor implementation that extracts comprehensive usage statistics
    /// from JSON streaming responses, capturing all fields in the response.
    /// </summary>
    public class MultiLineAllUsageProcessor : JsonStreamProcessor
    {
        // Pre-compiled regex for extracting usage/usageMetadata JSON blocks from streaming responses
        private static readonly Regex s_usageJsonRegex = new(
            @"""(?:[uU]sage|[uU]sage[mM]etadata)"":\s*(\{(?:[^{}]|(?<open>\{)|(?<-open>\}))*(?(open)(?!))\})",
            RegexOptions.Singleline | RegexOptions.Compiled);

        protected override int MaxLines => 50;
        protected override int MinLineLength => 1;

        /// <summary>
        /// Processes the last lines to extract comprehensive statistics from the JSON response.
        /// Recursively extracts all fields using dot notation for nested objects.
        /// </summary>
        /// <param name="lastLines">Array of the last significant lines from the stream.</param>
        /// <param name="primaryLine">The primary line to process.</param>
        /// <summary>
        /// Processes the last lines to extract comprehensive statistics from the JSON response.
        /// Extracts all fields using dot notation for nested objects.
        /// </summary>
        /// <param name="lastLines">Array of the last significant lines from the stream.</param>
        /// <param name="primaryLine">The primary line to process.</param>
        protected override void ProcessLastLines(string[] lastLines, string primaryLine)
        {
            // Non-streaming responses: the captured lines are the complete JSON document. Read only the
            // top-level usage, so a "usage" object inside content (e.g. a tool_use input) is never picked up.
            // Streaming responses (SSE) never parse as a single JSON object and fall through unchanged.
            if (TryExtractTopLevelUsage(lastLines))
            {
                return;
            }

            //  the usage JSON is spread over multiple lines.  We need to know where it starts and end.
            int startIndex = Array.IndexOf(lastLines, primaryLine);
            var input = string.Join(" ", lastLines[startIndex..]);

            var match = s_usageJsonRegex.Match(input);
            var jsonBlock = String.Empty;

            if (match.Success)
            {
                jsonBlock = @"{""usage"": " + match.Groups[1].Value + @"}"; // This is the JSON object after "usage"

                // Extract the JSON block
                //jsonBlock = string.Join("\n", lastLines[startIndex..(endIndex + 1)]);
                try
                {
                    var jsonNode = ParseJsonLine(jsonBlock);
                    if (jsonNode != null)
                    {
                        ExtractAllFields(jsonNode, "Usage");
                    }
                }
                catch (Exception ex)
                {
                    data["ParseError"] = ex.Message;
                }
            }
            else
            {
                // Console.WriteLine("Couldn't parse it");
            }


        }

        // Only attempt a full JSON parse below this size; larger bodies (e.g. big embeddings responses)
        // skip it and use the regex path exactly as before, to bound CPU/memory.
        private const int MaxDocumentParseChars = 256 * 1024;

        /// <summary>
        /// Parses the captured lines as one JSON object and extracts its top-level "usage" / "usageMetadata"
        /// object. Returns false (no data written) for SSE streams, partial or oversized bodies, or when the
        /// top-level usage has no token counts - the caller then falls back to the existing regex logic.
        /// </summary>
        private bool TryExtractTopLevelUsage(string[] lines)
        {
            var text = string.Join("\n", lines).Trim();
            if (text.Length == 0 || text.Length > MaxDocumentParseChars || text[0] != '{')
            {
                return false;
            }

            if (ParseJsonLine(text) is not JsonObject root ||
                (root["usage"] ?? root["usageMetadata"]) is not JsonObject usage ||
                !IsTokenUsage(usage))
            {
                return false;
            }

            ExtractAllFields(new JsonObject { ["usage"] = usage.DeepClone() }, "Usage");
            return true;
        }

        /// <summary>
        /// True if the object contains token counts (input_tokens, prompt_tokens, promptTokenCount, ...).
        /// </summary>
        private static bool IsTokenUsage(JsonObject usage)
        {
            foreach (var (key, value) in usage)
            {
                if (value is JsonValue &&
                    (key.EndsWith("tokens", StringComparison.OrdinalIgnoreCase) ||
                     key.EndsWith("TokenCount", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Populates event data with comprehensive statistics and provides backward compatibility.
        /// </summary>
        protected override void PopulateEventData(IDictionary<string, string> eventData, HttpResponseHeaders headers)
        {
            // Copy all captured data to the event data
            foreach (var kvp in data)
            {
                // Convert key to PascalCase: usage.foo_bar => Usage.Foo_Bar
                var convertedKey = ConvertToPascalCase(kvp.Key);
                eventData[convertedKey] = kvp.Value;
            }
        }

    }
}