using System.Text;
using MarketplaceHub.Infrastructure.Alerts;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L30-6: one recipient the mail server refuses kept the alert from all of them.
public sealed class AlertEmailRefusedRecipientTests
{
    private const string Refusal = "550 5.1.1 The email account does not exist";

    [Fact]
    public async Task TheOthersGetTheMessage_AndTheRefusedAddressIsNamed()
    {
        var server = new Server("250 ok", Refusal, "250 ok");
        var refused = await Assert.ThrowsAsync<AlertEmailException>(() => SendAsync(server, "a@example.com", "wrong@example.com", "c@example.com"));
        Assert.Equal(AlertEmailRules.SomeRefusedCode, refused.Code);
        Assert.Contains("wrong@example.com", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("a@example.com", refused.Message, StringComparison.Ordinal);
        Assert.Equal(["a@example.com", "wrong@example.com", "c@example.com"], server.Asked);
        Assert.True(server.GotMessage);
    }

    [Fact]
    public async Task NoMessageIsSent_WhenEveryRecipientIsRefused()
    {
        var server = new Server(Refusal, Refusal);
        var refused = await Assert.ThrowsAsync<AlertEmailException>(() => SendAsync(server, "a@example.com", "b@example.com"));
        Assert.Equal("ALERT_EMAIL_RECIPIENT_REJECTED", refused.Code);
        Assert.False(server.GotMessage);
    }

    private static Task SendAsync(Server server, params string[] recipients) =>
        SmtpDialogue.RunAsync(server, new AlertEmailCredentials("sender@gmail.com", recipients, "abcdefghijklmnop"), "Subject: x\r\n\r\ntext\r\n", CancellationToken.None);

    // Answers RCPT with the given replies in turn and everything else with what the step expects.
    private sealed class Server(params string[] recipientReplies) : MemoryStream
    {
        private readonly Queue<string> replies = new(recipientReplies);
        private byte[] answer = "220 ready\r\n"u8.ToArray();
        private int read;
        public List<string> Asked { get; } = [];
        public bool GotMessage { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var part = answer.AsSpan(read, Math.Min(buffer.Length, answer.Length - read));
            part.CopyTo(buffer);
            read += part.Length;
            return part.Length;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var line = Encoding.UTF8.GetString(buffer.Span);
            var reply = "250 ok";
            if (line.StartsWith("AUTH", StringComparison.Ordinal)) reply = "235 ok";
            else if (line.StartsWith("RCPT TO:<", StringComparison.Ordinal)) { Asked.Add(line[9..line.IndexOf('>', StringComparison.Ordinal)]); reply = replies.Dequeue(); }
            else if (line == "DATA\r\n") reply = "354 go";
            else if (line.EndsWith("\r\n.\r\n", StringComparison.Ordinal)) GotMessage = true;
            (answer, read) = (Encoding.UTF8.GetBytes(reply + "\r\n"), 0);
            return ValueTask.CompletedTask;
        }
    }
}
