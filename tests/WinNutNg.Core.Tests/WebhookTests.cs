using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;

namespace WinNutNg.Core.Tests;

public sealed class WebhookTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture));
    private readonly FakeHandler _handler = new();
    private readonly HttpClient _http;

    public WebhookTests()
    {
        _handler.Clock = _time;
        _http = new HttpClient(_handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => _http.Dispose();

    private ActionContext Context(string detail = "", string message = "Power failure: running on battery.", bool test = false) =>
        new(new UpsEvent(UpsEventKind.OnBattery, Guid.NewGuid(), "Rack \"A\"", _time.GetUtcNow(), new UpsSnapshot
        {
            UpsName = "ups",
            Timestamp = _time.GetUtcNow(),
            Variables = new Dictionary<string, string> { ["ups.status"] = "OB DISCHRG" },
            BatteryCharge = 87.5,
            BatteryRuntime = TimeSpan.FromSeconds(1234.4),
        }, detail), "ups@nas:3493", test, message);

    private static WebhookActionSettings Hook(string url, string body = "", string contentType = "application/json", string method = "POST",
        string headers = "") => new() { Url = url, Body = body, ContentType = contentType, Method = method, Headers = headers };

    private Task<ActionResult> SendAsync(WebhookActionSettings settings, ActionContext? context = null) =>
        WebhookSender.SendAsync(settings, context ?? Context(), _http, _time);

    /// <summary>Moves fake time on until the send finishes, so retry waits and per-try timeouts pass.</summary>
    private async Task<ActionResult> SendWithTimeAsync(WebhookActionSettings settings)
    {
        var send = SendAsync(settings);
        for (var i = 0; i < 400 && !send.IsCompleted; i++)
        {
            await Task.Delay(5);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(send.IsCompleted, "the webhook gave up in time");
        return await send;
    }

    [Fact]
    public void Template_fills_known_placeholders_and_leaves_the_rest()
    {
        var text = ActionTemplate.Expand("{ups} {EVENT} {charge} {runtime} {test} {nope} {} {ups_id}", Context(test: true));
        Assert.Equal("Rack \"A\" OnBattery 87.5 1234 true {nope} {} ups@nas:3493", text);
    }

    [Fact]
    public void Template_escapes_values_for_json_but_not_the_template_itself()
    {
        var body = ActionTemplate.Expand("""{ "ups": "{ups}", "detail": "{detail}", "n": {"x": 1} }""",
            Context(detail: "line one\nline \\two\\ é"), ActionTemplate.JsonEscape);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("Rack \"A\"", json.RootElement.GetProperty("ups").GetString());
        Assert.Equal("line one\nline \\two\\ é", json.RootElement.GetProperty("detail").GetString());
        Assert.Contains("é", body, StringComparison.Ordinal);
        Assert.Equal(1, json.RootElement.GetProperty("n").GetProperty("x").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_json_preset_stays_valid_json_whatever_the_ups_says(bool test)
    {
        var context = Context(detail: "a \"quoted\"\r\nreason\t{ups}", message: "it's \"bad\"\n", test: test);
        foreach (var preset in WebhookPresets.All.Where(p => ActionTemplate.IsJson(p.ContentType)))
        {
            using var json = JsonDocument.Parse(ActionTemplate.Expand(preset.Body, context, ActionTemplate.JsonEscape));
            Assert.Equal(JsonValueKind.Object, json.RootElement.ValueKind);
        }

        Assert.Contains(WebhookPresets.All, p => p.Id == "ntfy" && !ActionTemplate.IsJson(p.ContentType));
        Assert.Equal(WebhookPresets.All.Count, WebhookPresets.All.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public async Task Posts_the_body_with_headers_and_reports_only_the_host()
    {
        var result = await SendAsync(Hook("https://hooks.example.test/hook/SECRET-TOKEN?ups={ups}",
            """{ "text": "{message}" }""", headers: "Authorization: Bearer abc\r\nTitle: {ups}: {event}\n\n"));

        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        Assert.Equal("hooks.example.test answered 200 OK.", result.Detail);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://hooks.example.test/hook/SECRET-TOKEN?ups=Rack%20%22A%22", request.Uri.AbsoluteUri);
        Assert.Equal("""{ "text": "Power failure: running on battery." }""", request.Body);
        Assert.Equal("application/json; charset=utf-8", request.ContentType);
        Assert.Equal("Bearer abc", request.Headers["Authorization"]);
        Assert.Equal("Rack \"A\": OnBattery", request.Headers["Title"]);
    }

    [Fact]
    public async Task The_ntfy_preset_sends_its_title_tags_and_priority_as_headers()
    {
        var settings = new WebhookActionSettings();
        Assert.Single(WebhookPresets.All, p => p.Id == "ntfy").ApplyTo(settings);
        settings.Url = "https://ntfy.example.test/winnut-topic";

        var result = await SendAsync(settings);

        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal("Power failure: running on battery.", request.Body);
        Assert.Equal("Rack \"A\": OnBattery", request.Headers["Title"]);
        Assert.Equal("electric_plug", request.Headers["Tags"]);
        Assert.Equal("3", request.Headers["Priority"]);
    }

    [Fact]
    public async Task A_value_from_the_ups_cannot_add_a_header_line()
    {
        await SendAsync(Hook("https://example.test/", "x", "text/plain", headers: "X-Detail: {detail}"),
            Context(detail: "boom\r\nX-Injected: yes"));

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("boom X-Injected: yes", request.Headers["X-Detail"]);
        Assert.False(request.Headers.ContainsKey("X-Injected"));
        Assert.Equal("text/plain; charset=utf-8", request.ContentType);
    }

    [Fact]
    public async Task Get_sends_no_body()
    {
        var result = await SendAsync(Hook("http://example.test/ping?e={event}", "ignored", method: "GET"));

        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(request.Body);
    }

    [Theory]
    [InlineData(null, "No URL is set.")]
    [InlineData("ftp://example.test/x", "The URL isn't a valid http:// or https:// address.")]
    [InlineData("not a url", "The URL isn't a valid http:// or https:// address.")]
    public async Task Bad_urls_fail_without_sending(string? url, string message)
    {
        var result = await SendAsync(new WebhookActionSettings { Url = url });
        Assert.Equal(new ActionResult(ActionOutcome.Failed, message), result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task A_url_saved_by_someone_else_says_so()
    {
        var result = await SendAsync(new WebhookActionSettings { ProtectedUrl = "bm90IGZvciB0aGlzIHVzZXI=" });
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Contains("can't be decrypted", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Malformed_headers_fail_without_sending()
    {
        var result = await SendAsync(Hook("https://example.test/", headers: "Authorization Bearer abc"));
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Empty(_handler.Requests);
        Assert.Null(WebhookSender.ParseHeaders("Bad Name: x"));
        Assert.Equal([("A", "b: c"), ("D", "")], WebhookSender.ParseHeaders(" A : b: c \r\n\r\nD:"));
    }

    [Fact]
    public async Task A_client_error_is_final()
    {
        _handler.Answers.Enqueue(HttpStatusCode.NotFound);
        var result = await SendAsync(Hook("https://example.test/hook/TOKEN"));

        Assert.Equal(new ActionResult(ActionOutcome.Failed, "example.test answered 404 Not Found."), result);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task Server_errors_and_rate_limits_are_tried_again()
    {
        _handler.Answers.Enqueue(HttpStatusCode.InternalServerError);
        _handler.Answers.Enqueue(HttpStatusCode.TooManyRequests);
        _handler.Answers.Enqueue(HttpStatusCode.NoContent);

        var result = await SendWithTimeAsync(Hook("https://example.test/hook"));

        Assert.Equal(new ActionResult(ActionOutcome.Succeeded, "example.test answered 204 No Content."), result);
        Assert.Equal(3, _handler.Requests.Count);
        var times = _handler.Requests.Select(r => r.Time).ToList();
        Assert.True(times[1] - times[0] >= TimeSpan.FromSeconds(5));
        Assert.True(times[2] - times[1] >= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Gives_up_after_three_tries_that_never_answer()
    {
        _handler.Hang = true;

        var result = await SendWithTimeAsync(Hook("https://slow.example.test/hook/TOKEN"));

        Assert.Equal(new ActionResult(ActionOutcome.Failed, "slow.example.test didn't answer within 10 s. Gave up after 3 tries."), result);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task Unreachable_hosts_are_reported_without_the_path()
    {
        _handler.Fail = true;

        var result = await SendWithTimeAsync(Hook("https://down.example.test/hook/TOKEN"));

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.StartsWith("Couldn't reach down.example.test: ", result.Detail, StringComparison.Ordinal);
        Assert.EndsWith("Gave up after 3 tries.", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("TOKEN", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_default_runner_sends_webhook_actions()
    {
        var action = new EventAction { Type = EventActionType.Webhook, Webhook = Hook("https://example.test/", """{ "m": "{message}" }""") };

        var result = await ActionDispatcher.DefaultRunner(requireTrustedPrograms: true, _http, _time)(action, Context(), CancellationToken.None);

        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        Assert.Equal("""{ "m": "Power failure: running on battery." }""", Assert.Single(_handler.Requests).Body);
    }

    [Fact]
    public void Secrets_are_named_per_action_and_reach_the_settings()
    {
        var action = new EventAction { Type = EventActionType.Webhook };
        var secrets = action.Secrets();
        Assert.Equal(["webhook.url", "webhook.headers", "email.password", "ssh.password", "ssh.key", "ssh.passphrase"], secrets.Select(s => s.Name));
        Assert.Equal($"{action.Id}:webhook.url", secrets[0].Key(action.Id));

        secrets[0].Set("u");
        secrets[1].Set("h");
        Assert.Equal(("u", "h"), (action.Webhook.ProtectedUrl, action.Webhook.ProtectedHeaders));
        Assert.Equal("u", secrets[0].Get());
    }

    private sealed record Seen(HttpMethod Method, Uri Uri, string? Body, string? ContentType, Dictionary<string, string> Headers,
        DateTimeOffset Time);

    private sealed class FakeHandler : HttpMessageHandler
    {
        public ConcurrentQueue<HttpStatusCode> Answers { get; } = new();

        public List<Seen> Requests { get; } = [];

        public bool Hang { get; set; }

        public bool Fail { get; set; }

        public TimeProvider Clock { get; set; } = TimeProvider.System;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .Where(h => h.Key != "Content-Type")
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add(new(request.Method, request.RequestUri!, body, request.Content?.Headers.ContentType?.ToString(), headers,
                    Clock.GetUtcNow()));
            }

            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (Fail)
            {
                throw new HttpRequestException("No such host is known.");
            }

            return new HttpResponseMessage(Answers.TryDequeue(out var code) ? code : HttpStatusCode.OK);
        }
    }
}
