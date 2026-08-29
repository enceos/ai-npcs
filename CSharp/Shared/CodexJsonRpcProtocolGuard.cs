using System.IO;
using System.Text;
using System.Text.Json;

namespace AI_NPCs
{
    internal static class CodexJsonRpcProtocolGuard
    {
        internal static bool TryCreateMethodNotFoundResponse(
            JsonElement message,
            out string response)
        {
            response = string.Empty;
            if (message.ValueKind != JsonValueKind.Object ||
                !message.TryGetProperty("method", out JsonElement method) ||
                method.ValueKind != JsonValueKind.String ||
                !message.TryGetProperty("id", out JsonElement id))
            {
                return false;
            }

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WritePropertyName("id");
                id.WriteTo(writer);
                writer.WritePropertyName("error");
                writer.WriteStartObject();
                writer.WriteNumber("code", -32601);
                writer.WriteString("message", "Method not found");
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            response = Encoding.UTF8.GetString(stream.ToArray());
            return true;
        }

        internal static bool TryCreateMethodNotFoundResponse(
            string message,
            out string response)
        {
            response = string.Empty;
            if (string.IsNullOrWhiteSpace(message)) { return false; }
            try
            {
                using JsonDocument document = JsonDocument.Parse(message);
                return TryCreateMethodNotFoundResponse(document.RootElement, out response);
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
