namespace WinNutNg.Core.Actions;

/// <summary>A starting point for a webhook: the URL to complete (the part in angle brackets), method, body and headers.</summary>
public sealed record WebhookPreset(string Id, string Name, string UrlPattern, string Method, string ContentType, string Body,
    string Headers = "")
{
    public void ApplyTo(WebhookActionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Url = UrlPattern;
        settings.Method = Method;
        settings.ContentType = ContentType;
        settings.Body = Body;
        settings.Headers = Headers;
    }
}

public static class WebhookPresets
{
    // Every field a receiver might want, as strings except test, so a missing reading stays valid JSON.
    private const string AllFields =
        """
        {
          "event": "{event}",
          "ups": "{ups}",
          "ups_id": "{ups_id}",
          "status": "{status}",
          "charge": "{charge}",
          "runtime": "{runtime}",
          "time": "{time}",
          "detail": "{detail}",
          "message": "{message}",
          "test": {test}
        }
        """;

    public static IReadOnlyList<WebhookPreset> All { get; } =
    [
        new("ntfy", "ntfy", "https://ntfy.sh/<topic>", "POST", "text/plain", "{message}", "Title: {ups}: {event}\nTags: electric_plug"),
        new("discord", "Discord", "https://discord.com/api/webhooks/<id>/<token>", "POST", "application/json",
            """{ "content": "**{ups}**: {message}" }"""),
        new("slack", "Slack", "https://hooks.slack.com/services/<T…>/<B…>/<token>", "POST", "application/json",
            """{ "text": "*{ups}*: {message}" }"""),
        new("homeassistant", "Home Assistant", "http://homeassistant.local:8123/api/webhook/<webhook_id>", "POST", "application/json", AllFields),
        new("gotify", "Gotify", "https://<gotify-server>/message?token=<app-token>", "POST", "application/json",
            """{ "title": "{ups}: {event}", "message": "{message}", "priority": 5 }"""),
        new("json", "JSON", "https://<server>/<path>", "POST", "application/json", AllFields),
    ];
}
