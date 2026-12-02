using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace WinNutNg.Core.Actions;

/// <summary>
/// Calls a webhook action: 10 s per try, 3 tries, waiting 5 s and then 30 s between them. A 4xx answer (other than 408
/// and 429) is final: asking again won't change it. The URL is never logged or reported, since it often holds a token;
/// only its host is.
/// </summary>
public static class WebhookSender
{
    public static readonly TimeSpan TryTimeout = TimeSpan.FromSeconds(10);

    public static readonly IReadOnlyList<TimeSpan> RetryWaits = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    public static async Task<ActionResult> SendAsync(WebhookActionSettings settings, ActionContext context, HttpClient http,
        TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(http);
        time ??= TimeProvider.System;

        var template = settings.Url?.Trim();
        if (string.IsNullOrWhiteSpace(template))
        {
            return new(ActionOutcome.Failed, settings.ProtectedUrl is null
                ? "No URL is set."
                : "The URL can't be decrypted here; it was saved by another Windows user or computer. Enter it again.");
        }

        if (!Uri.TryCreate(ActionTemplate.Expand(template, context, Uri.EscapeDataString), UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
        {
            return new(ActionOutcome.Failed, "The URL isn't a valid http:// or https:// address.");
        }

        if (ParseHeaders(settings.Headers) is not { } headers)
        {
            return new(ActionOutcome.Failed, "Each header must be on its own line as Name: value.");
        }

        var body = settings.Method == "GET"
            ? null
            : ActionTemplate.Expand(settings.Body, context, ActionTemplate.IsJson(settings.ContentType) ? ActionTemplate.JsonEscape : null);

        string? last = null;
        for (var attempt = 0; attempt <= RetryWaits.Count; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(RetryWaits[attempt - 1], time, cancellationToken).ConfigureAwait(false);
            }

            using var request = new HttpRequestMessage(settings.Method == "GET" ? HttpMethod.Get : HttpMethod.Post, url);
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(settings.ContentType, out var type)
                    ? type
                    : new MediaTypeHeaderValue("text/plain");
                request.Content.Headers.ContentType.CharSet ??= "utf-8";
            }

            foreach (var (name, value) in headers)
            {
                // A value from the UPS must not be able to start a header of its own.
                var expanded = ActionTemplate.Expand(value, context).ReplaceLineEndings(" ");
                if (!request.Headers.TryAddWithoutValidation(name, expanded))
                {
                    request.Content?.Headers.TryAddWithoutValidation(name, expanded);
                }
            }

            using var tryTimeout = new CancellationTokenSource(TryTimeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, tryTimeout.Token);
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    return new(ActionOutcome.Succeeded, $"{url.Host} answered {code} {response.ReasonPhrase}.");
                }

                last = $"{url.Host} answered {code} {response.ReasonPhrase}.";
                if (code is >= 400 and < 500 && response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests))
                {
                    return new(ActionOutcome.Failed, last);
                }
            }
            catch (OperationCanceledException) when (tryTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                last = $"{url.Host} didn't answer within {TryTimeout.TotalSeconds:0} s.";
            }
            catch (HttpRequestException ex)
            {
                // The message can name the host but never the path or query, where tokens live.
                last = $"Couldn't reach {url.Host}: {ex.Message}";
            }
        }

        return new(ActionOutcome.Failed, $"{last} Gave up after {RetryWaits.Count + 1} tries.");
    }

    /// <summary>Header lines as name and value pairs, or null if a line isn't <c>Name: value</c>.</summary>
    public static List<(string Name, string Value)>? ParseHeaders(string? text)
    {
        var headers = new List<(string, string)>();
        foreach (var raw in (text ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || line[..colon].Trim().Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                return null;
            }

            headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }

        return headers;
    }
}
