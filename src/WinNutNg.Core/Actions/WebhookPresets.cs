namespace WinNutNg.Core.Actions;

/// <summary>A starting point for a webhook: the URL to complete (the part in angle brackets), method, body and headers.</summary>
public sealed record WebhookPreset(string Id, string Name, string UrlPattern, string Method, string ContentType, string Body,
    string Headers = "")
{
    /// <summary>The name, which is also what a screen reader reads for it in a list.</summary>
    public override string ToString() => Name;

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

    private const string TeamsCard =
        """
        {
          "type": "message",
          "attachments": [
            {
              "contentType": "application/vnd.microsoft.card.adaptive",
              "content": {
                "$schema": "http://adaptivecards.io/schemas/adaptive-card.json",
                "type": "AdaptiveCard",
                "version": "1.4",
                "body": [
                  { "type": "TextBlock", "text": "{ups}: {event}", "weight": "Bolder", "wrap": true },
                  { "type": "TextBlock", "text": "{message}", "wrap": true }
                ]
              }
            }
          ]
        }
        """;

    public static IReadOnlyList<WebhookPreset> All { get; } =
    [
        // The topic stays in the URL, which is stored encrypted, so the priority goes in a header (high for urgent events).
        new("ntfy", "ntfy", "https://ntfy.sh/<topic>", "POST", "text/plain", "{message}",
            "Title: {ups}: {event}\nTags: electric_plug\nPriority: {priority:4:3}"),
        new("discord", "Discord", "https://discord.com/api/webhooks/<id>/<token>", "POST", "application/json",
            """{ "content": "**{ups}**: {message}" }"""),
        new("slack", "Slack", "https://hooks.slack.com/services/<T…>/<B…>/<token>", "POST", "application/json",
            """{ "text": "*{ups}*: {message}" }"""),
        new("homeassistant", "Home Assistant", "http://homeassistant.local:8123/api/webhook/<webhook_id>", "POST", "application/json", AllFields),
        new("gotify", "Gotify", "https://<gotify-server>/message?token=<app-token>", "POST", "application/json",
            """{ "title": "{ups}: {event}", "message": "{message}", "priority": {priority:8:5} }"""),
        // A bot token goes in the URL, which is stored encrypted; the chat is the bot's chat with you, a group or a channel.
        new("telegram", "Telegram", "https://api.telegram.org/bot<bot-token>/sendMessage", "POST", "application/json",
            """{ "chat_id": "<chat-id>", "text": "{ups}: {message}" }"""),
        // Pushover takes its keys in the body only, which isn't encrypted as the URL and headers are.
        new("pushover", "Pushover", "https://api.pushover.net/1/messages.json", "POST", "application/json",
            """{ "token": "<app-token>", "user": "<user-key>", "title": "{ups}: {event}", "message": "{message}", "priority": {priority} }"""),
        // A Teams Workflows webhook ("Post to a channel when a webhook request is received"); Office 365 connectors are retired.
        new("teams", "Microsoft Teams", "https://<workflow-url>", "POST", "application/json", TeamsCard),
        new("json", "JSON", "https://<server>/<path>", "POST", "application/json", AllFields),
    ];
}
