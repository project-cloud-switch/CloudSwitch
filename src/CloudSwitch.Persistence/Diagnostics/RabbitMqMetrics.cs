using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;

namespace CloudSwitch.Persistence.Diagnostics;

public static class RabbitMqMetrics
{
    public static async Task<IReadOnlyDictionary<string, long>> ReadQueueLengthsAsync(
        Uri managementAddress, string virtualHost, string username, string password, CancellationToken cancellationToken)
    {
        using var client = new HttpClient { BaseAddress = managementAddress, Timeout = TimeSpan.FromSeconds(3) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        var queues = await client.GetFromJsonAsync<List<QueueMetrics>>(
            $"/api/queues/{Uri.EscapeDataString(virtualHost)}", cancellationToken) ?? [];
        return queues.ToDictionary(item => item.Name, item => item.Messages);
    }

    private sealed record QueueMetrics(string Name, long Messages);
}
