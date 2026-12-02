using System.Net;
using System.Net.Mail;
using System.Security.Authentication;
using System.Text;

namespace WinNutNg.Core.Actions;

/// <summary>
/// Sends an email action with <see cref="SmtpClient"/>: port 587 with STARTTLS, or a plain relay on port 25. 30 s per
/// try and 3 tries, waiting as a webhook does. A permanent refusal (a 5xx reply, a rejected sign-in or recipient, an
/// untrusted certificate) is final. The password never appears in a result.
/// </summary>
public static class EmailSender
{
    public static readonly TimeSpan TryTimeout = TimeSpan.FromSeconds(30);

    public static async Task<ActionResult> SendAsync(EmailActionSettings settings, ActionContext context, TimeProvider? time = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(context);
        time ??= TimeProvider.System;

        if (Check(settings) is { } problem)
        {
            return new(ActionOutcome.Failed, problem);
        }

        var from = new MailAddress(settings.From);
        var to = settings.To.Select(t => new MailAddress(t)).ToList();
        NetworkCredential? credentials = null;
        if (settings.UserName.Length > 0)
        {
            if (settings.Password is not { } password)
            {
                return new(ActionOutcome.Failed, settings.ProtectedPassword is null
                    ? "A user name is set but no password."
                    : "The password can't be decrypted here; it was saved by another Windows user or computer. Enter it again.");
            }

            credentials = new NetworkCredential(settings.UserName, password);
        }

        // A value from the UPS must not be able to start a header of its own.
        var subject = ActionTemplate.Expand(settings.Subject, context).ReplaceLineEndings(" ");
        var body = ActionTemplate.Expand(settings.Body, context).ReplaceLineEndings("\r\n");
        var server = settings.Server;

        string? last = null;
        for (var attempt = 0; attempt <= WebhookSender.RetryWaits.Count; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(WebhookSender.RetryWaits[attempt - 1], time, cancellationToken).ConfigureAwait(false);
            }

            using var message = new MailMessage
            {
                From = from,
                Subject = subject,
                Body = body,
                IsBodyHtml = false,
                SubjectEncoding = Encoding.UTF8,
                BodyEncoding = Encoding.UTF8,
                HeadersEncoding = Encoding.UTF8,
            };
            foreach (var address in to)
            {
                message.To.Add(address);
            }

            using var client = new SmtpClient(server, settings.Port)
            {
                DeliveryMethod = SmtpDeliveryMethod.Network,
                EnableSsl = settings.Security == EmailSecurity.StartTls,
                UseDefaultCredentials = false,
                Credentials = credentials,
                Timeout = (int)TryTimeout.TotalMilliseconds,
            };

            using var tryTimeout = new CancellationTokenSource(TryTimeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, tryTimeout.Token);
            try
            {
                await client.SendMailAsync(message, linked.Token).ConfigureAwait(false);
                return new(ActionOutcome.Succeeded, to.Count == 1
                    ? $"Sent to {to[0].Address} through {server}."
                    : $"Sent to {to.Count} recipients through {server}.");
            }
            catch (OperationCanceledException) when (tryTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                last = $"{server} didn't answer within {TryTimeout.TotalSeconds:0} s.";
            }
            catch (SmtpException ex)
            {
                last = Describe(server, ex);
                if (IsFinal(ex))
                {
                    return new(ActionOutcome.Failed, last);
                }
            }
        }

        return new(ActionOutcome.Failed, $"{last} Gave up after {WebhookSender.RetryWaits.Count + 1} tries.");
    }

    /// <summary>What is wrong with the settings before anything is sent, or null.</summary>
    public static string? Check(EmailActionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.Server))
        {
            return "No mail server is set.";
        }

        if (settings.Port == 465)
        {
            return "Port 465 (TLS from the first byte) isn't supported. Use port 587 with STARTTLS, which mail providers also offer.";
        }

        if (!MailAddress.TryCreate(settings.From, out _))
        {
            return "The From address isn't a valid email address.";
        }

        if (settings.To.Count == 0)
        {
            return "No recipient is set.";
        }

        return settings.To.FirstOrDefault(t => !MailAddress.TryCreate(t, out _)) is { } bad
            ? $"\"{bad}\" isn't a valid email address."
            : null;
    }

    // 5xx is permanent (bad sign-in, unknown recipient, relaying denied); 4xx and failures to connect may pass.
    private static bool IsFinal(SmtpException ex) =>
        (int)ex.StatusCode >= 500 || ex.InnerException is AuthenticationException
        || ex.Message.Contains("secure connection", StringComparison.OrdinalIgnoreCase);

    private static string Describe(string server, SmtpException ex)
    {
        // "Failure sending mail." says nothing; the inner exception says why.
        var reason = ex.InnerException is { } inner && ex.StatusCode == SmtpStatusCode.GeneralFailure
            ? $"{ex.Message} {inner.Message}"
            : ex.Message;
        return ex is SmtpFailedRecipientException { FailedRecipient: { Length: > 0 } recipient }
            ? $"{server} refused {recipient.Trim('<', '>')}: {reason.Trim()}"
            : $"{server}: {reason.Trim()}";
    }
}
