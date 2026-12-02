using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Time.Testing;
using WinNutNg.Core.Actions;
using WinNutNg.Core.Engine;
using WinNutNg.Core.Monitoring;
using WinNutNg.Testing;

namespace WinNutNg.Core.Tests;

public sealed class EmailTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture));
    private readonly FakeSmtpServer _server = new();

    public Task InitializeAsync()
    {
        _server.Start();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    private ActionContext Context(string detail = "") =>
        new(new UpsEvent(UpsEventKind.OnBattery, Guid.NewGuid(), "Büro", _time.GetUtcNow(), new UpsSnapshot
        {
            UpsName = "ups",
            Timestamp = _time.GetUtcNow(),
            Variables = new Dictionary<string, string> { ["ups.status"] = "OB DISCHRG" },
            BatteryCharge = 87,
        }, detail), "ups@nas:3493", false, "Stromausfall: läuft auf Batterie (87 %).");

    private EmailActionSettings Mail(params string[] to) => new()
    {
        Server = "127.0.0.1",
        Port = _server.Port,
        Security = EmailSecurity.None,
        From = "WinNUT-ng <winnut@example.test>",
        To = to.Length > 0 ? [.. to] : ["admin@example.test"],
    };

    private Task<ActionResult> SendAsync(EmailActionSettings settings, ActionContext? context = null) =>
        EmailSender.SendAsync(settings, context ?? Context(), _time);

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), $"timed out waiting for {what}");
    }

    /// <summary>Moves fake time on, a second at a time, until <paramref name="condition"/> holds.</summary>
    private async Task AdvanceUntil(Func<bool> condition, string what)
    {
        for (var i = 0; i < 3000 && !condition(); i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10);
        }

        Assert.True(condition(), $"timed out waiting for {what}");
    }

    [Fact]
    public async Task Sends_through_a_relay_in_utf8()
    {
        var settings = Mail("admin@example.test", "ops@example.test");
        settings.Body = "{message}\nCharge: {charge} %";

        var result = await SendAsync(settings);

        Assert.Equal(new ActionResult(ActionOutcome.Succeeded, "Sent to 2 recipients through 127.0.0.1."), result);
        var mail = Assert.Single(_server.Messages);
        Assert.Equal("winnut@example.test", mail.From);
        Assert.Equal(["admin@example.test", "ops@example.test"], mail.To);
        Assert.Equal("Büro: OnBattery", mail.Subject);
        Assert.Equal("Stromausfall: läuft auf Batterie (87 %).\r\nCharge: 87 %", mail.Body);
        Assert.False(mail.OverTls);
        Assert.Null(mail.User);
    }

    [Fact]
    public async Task A_value_from_the_ups_cannot_add_a_header()
    {
        var settings = Mail();
        settings.Subject = "{ups}: {detail}";

        await SendAsync(settings, Context(detail: "boom\r\nBcc: evil@example.test"));

        var mail = Assert.Single(_server.Messages);
        Assert.Equal("Büro: boom Bcc: evil@example.test", mail.Subject);
        Assert.Equal(["admin@example.test"], mail.To);
        Assert.Equal(string.Empty, mail.Header("Bcc"));
    }

    [Fact]
    public async Task Signs_in_when_a_user_name_is_set()
    {
        (_server.Username, _server.Password) = ("monuser", "s3cret");
        var settings = Mail();
        settings.UserName = "monuser";
        settings.Password = "s3cret";

        var result = await SendAsync(settings);

        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        Assert.Equal("monuser", Assert.Single(_server.Messages).User);
    }

    [Fact]
    public async Task A_rejected_password_is_final_and_not_reported()
    {
        (_server.Username, _server.Password) = ("monuser", "s3cret");
        var settings = Mail();
        settings.UserName = "monuser";
        settings.Password = "wrong-one";

        var result = await SendAsync(settings);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.StartsWith("127.0.0.1: ", result.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-one", result.Detail, StringComparison.Ordinal);
        Assert.Empty(_server.Messages);
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task An_unknown_recipient_is_final()
    {
        _server.UnknownRecipients.Add("nobody@example.test");

        var result = await SendAsync(Mail("nobody@example.test"));

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Contains("nobody@example.test", result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, _server.ConnectionCount);
    }

    [Fact]
    public async Task Starttls_is_required_when_chosen()
    {
        var settings = Mail();
        settings.Security = EmailSecurity.StartTls;

        var result = await SendAsync(settings);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Contains("secure connection", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, _server.ConnectionCount);
        Assert.Empty(_server.Messages);
    }

    [Fact]
    public async Task Sends_over_starttls()
    {
        _server.Certificate = FakeNutServer.CreateSelfSignedCertificate();
        (_server.Username, _server.Password) = ("monuser", "s3cret");
        var settings = Mail();
        settings.Security = EmailSecurity.StartTls;
        settings.UserName = "monuser";
        settings.Password = "s3cret";

        // SmtpClient only takes a validation callback process-wide; the test certificate is self-signed.
#pragma warning disable SYSLIB0014
        var before = ServicePointManager.ServerCertificateValidationCallback;
        ServicePointManager.ServerCertificateValidationCallback = (_, certificate, _, _) =>
            certificate?.GetCertHashString() == _server.Certificate.GetCertHashString();
        try
        {
            var result = await SendAsync(settings);
            Assert.Equal(new ActionResult(ActionOutcome.Succeeded, "Sent to admin@example.test through 127.0.0.1."), result);
        }
        finally
        {
            ServicePointManager.ServerCertificateValidationCallback = before;
        }
#pragma warning restore SYSLIB0014

        var mail = Assert.Single(_server.Messages);
        Assert.True(mail.OverTls);
        Assert.Equal("monuser", mail.User);
    }

    [Fact]
    public async Task An_untrusted_certificate_is_final()
    {
        _server.Certificate = FakeNutServer.CreateSelfSignedCertificate();
        var settings = Mail();
        settings.Security = EmailSecurity.StartTls;

        var result = await SendAsync(settings);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.Equal(1, _server.ConnectionCount);
        Assert.Empty(_server.Messages);
    }

    [Fact]
    public async Task A_deferral_is_tried_again()
    {
        _server.TransientFailures = 2;

        var send = SendAsync(Mail());
        await Until(() => _server.Deferred == 1, "the first deferral");
        await AdvanceUntil(() => _server.ConnectionCount == 2, "the second try");
        await Until(() => _server.Deferred == 2, "the second deferral");
        await AdvanceUntil(() => _server.ConnectionCount == 3, "the third try");

        var result = await send;
        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        Assert.Single(_server.Messages);
        Assert.Equal(TimeSpan.FromSeconds(35), _time.GetUtcNow() - DateTimeOffset.Parse("2026-12-01T12:00:00Z", CultureInfo.InvariantCulture),
            new LooseSeconds(2));
    }

    [Fact]
    public async Task Gives_up_on_a_server_that_never_answers()
    {
        _server.Silent = true;

        var send = SendAsync(Mail());
        await AdvanceUntil(() => send.IsCompleted, "the email to give up");

        Assert.Equal(new ActionResult(ActionOutcome.Failed, "127.0.0.1 didn't answer within 30 s. Gave up after 3 tries."), await send);
        Assert.Equal(3, _server.ConnectionCount);
    }

    [Fact]
    public async Task Gives_up_on_a_server_that_isnt_there()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var settings = Mail();
        settings.Port = port;

        var send = SendAsync(settings);
        await AdvanceUntil(() => send.IsCompleted, "the email to give up");

        var result = await send;
        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.EndsWith("Gave up after 3 tries.", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", 587, "a@example.test", "b@example.test", "No mail server is set.")]
    [InlineData("mail.example.test", 465, "a@example.test", "b@example.test", "Port 465 (TLS from the first byte) isn't supported.")]
    [InlineData("mail.example.test", 587, "not an address", "b@example.test", "The From address isn't a valid email address.")]
    [InlineData("mail.example.test", 587, "a@example.test", "", "No recipient is set.")]
    [InlineData("mail.example.test", 587, "a@example.test", "b@example.test,oops", "\"oops\" isn't a valid email address.")]
    public async Task Bad_settings_fail_without_connecting(string server, int port, string from, string to, string message)
    {
        var settings = new EmailActionSettings { Server = server, Port = port, From = from, To = [to] };
        new EventAction { Email = settings }.Normalize();

        var result = await SendAsync(settings);

        Assert.Equal(ActionOutcome.Failed, result.Outcome);
        Assert.StartsWith(message, result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_or_foreign_password_says_so()
    {
        var settings = Mail();
        settings.UserName = "monuser";
        Assert.Equal("A user name is set but no password.", (await SendAsync(settings)).Detail);

        settings.ProtectedPassword = "bm90IGZvciB0aGlzIHVzZXI=";
        Assert.Contains("can't be decrypted", (await SendAsync(settings)).Detail, StringComparison.Ordinal);
        Assert.Equal(0, _server.ConnectionCount);
    }

    [Fact]
    public void Recipients_typed_on_one_line_are_split()
    {
        var action = new EventAction { Email = { To = ["a@example.test, b@example.test; A@example.test", " ", "c@example.test"], Port = 0 } };
        action.Normalize();
        Assert.Equal(["a@example.test", "b@example.test", "c@example.test"], action.Email.To);
        Assert.Equal(EmailActionSettings.DefaultPort, action.Email.Port);
    }

    [Fact]
    public async Task The_default_runner_sends_email_actions()
    {
        var action = new EventAction { Type = EventActionType.Email, Email = Mail() };

        var result = await ActionDispatcher.DefaultRunner(requireTrustedPrograms: true, time: _time)(action, Context(), CancellationToken.None);

        Assert.Equal(ActionOutcome.Succeeded, result.Outcome);
        Assert.Single(_server.Messages);
    }

    private sealed class LooseSeconds(int seconds) : IEqualityComparer<TimeSpan>
    {
        public bool Equals(TimeSpan x, TimeSpan y) => Math.Abs((x - y).TotalSeconds) <= seconds;

        public int GetHashCode(TimeSpan obj) => 0;
    }
}
