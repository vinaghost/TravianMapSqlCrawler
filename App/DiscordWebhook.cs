using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace App
{
    internal sealed record DiscordField(string Name, string Value, bool Inline);

    internal sealed record DiscordEmbed(string? Title, string Description, int Color, DiscordField[] Fields);

    internal sealed record DiscordMessage(string? Content, IReadOnlyList<DiscordEmbed> Embeds);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(DiscordMessage))]
    internal sealed partial class DiscordJsonContext : JsonSerializerContext
    {
    }

    internal sealed class DiscordWebhook(string url)
    {
        public static DiscordField Field(string name, IEnumerable<string> lines) => new(name, string.Join("\n", lines), true);

        public static DiscordEmbed Embed(string description, string? title, params DiscordField[] fields) => new(title, description, 0x008000, fields);

        public async Task SendAsync(string? content, IReadOnlyList<DiscordEmbed> embeds)
        {
            using var httpClient = new HttpClient();
            using var response = await httpClient.PostAsJsonAsync(url, new DiscordMessage(content, embeds), DiscordJsonContext.Default.DiscordMessage);
            if (!response.IsSuccessStatusCode)
            {
                Log.Error($"Discord webhook returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
        }
    }
}