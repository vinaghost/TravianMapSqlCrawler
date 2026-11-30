using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace App
{
    internal sealed class DiscordWebhook(string url)
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static object Field(string name, IEnumerable<string> lines) => new { name, value = string.Join("\n", lines), inline = true };

        public static object Embed(string description, string? title, params object[] fields) => new { title, description, color = 0x008000, fields };

        public async Task SendAsync(string? content, IEnumerable<object> embeds)
        {
            using var httpClient = new HttpClient();
            using var response = await httpClient.PostAsJsonAsync(url, new { content, embeds }, JsonOptions);
            if (!response.IsSuccessStatusCode)
            {
                Log.Error($"Discord webhook returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
        }
    }
}