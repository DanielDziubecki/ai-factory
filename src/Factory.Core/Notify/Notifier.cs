using System.Text;

namespace Factory.Core.Notify;

public enum Urgency
{
    /// <summary>A question or a failure: Daniel should look now.</summary>
    High,

    /// <summary>Summaries and things that can wait.</summary>
    Normal,
}

public sealed record Notification(string Title, string Body, Urgency Urgency, Uri? Link, IReadOnlyList<string> Tags);

public interface INotifier
{
    Task SendAsync(Notification notification, CancellationToken cancellationToken);
}

/// <summary>
/// ntfy (ADR-021): a POST to {server}/{topic}; the body is the message, the headers set title,
/// priority, tags and the link the notification opens. The topic name is the secret: anyone who
/// knows it can read and post, so it is long and random, and messages carry little. With a panel
/// (ADR-067), a push about an issue opens the panel's chat for it and keeps a GitHub button.
/// </summary>
public sealed class NtfyNotifier(HttpClient http, string server, string topic, Func<Uri, Uri?>? panelChat = null) : INotifier
{
    public const int MaxBody = 3500;   // ntfy's message limit is 4,096 bytes

    public async Task SendAsync(Notification notification, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{server.TrimEnd('/')}/{Uri.EscapeDataString(topic)}"))
        {
            Content = new StringContent(HttpLangfuseReader.Cap(notification.Body, MaxBody), Encoding.UTF8, "text/plain"),
        };
        // header values must be plain ASCII on one line
        request.Headers.Add("Title", Ascii(notification.Title));
        request.Headers.Add("Priority", notification.Urgency == Urgency.High ? "high" : "default");
        if (notification.Tags.Count > 0)
        {
            request.Headers.Add("Tags", string.Join(',', notification.Tags.Select(Ascii)));
        }

        if (notification.Link is not null)
        {
            var chat = panelChat?.Invoke(notification.Link);
            request.Headers.Add("Click", (chat ?? notification.Link).ToString());
            if (chat is not null)
            {
                // ntfy's action button: "view, <label>, <url>"; a GitHub issue URL has no comma
                request.Headers.Add("Actions", $"view, GitHub, {notification.Link}");
            }
        }

        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"ntfy answered HTTP {(int)response.StatusCode}");
        }
    }

    public static string Ascii(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            sb.Append(c is >= ' ' and <= '~' ? c : ' ');
        }

        return sb.ToString().Trim();
    }
}
