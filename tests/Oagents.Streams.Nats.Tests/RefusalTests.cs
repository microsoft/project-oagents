using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Oagents.Streams.Nats.Tests;

/// <summary>
/// A silo gives up on a copy for the quarantine only when JetStream refuses it for what it is, or for the stream's settings,
/// which it would again; other refusals pass, so the message comes again. A single NATS server can't refuse with most of them,
/// so they're judged here.
/// </summary>
public sealed class RefusalTests
{
    [Theory]
    [InlineData(400, 10054, true)] // Larger than the stream takes.
    [InlineData(400, 10097, true)] // Headers larger than JetStream takes.
    [InlineData(400, 10060, true)] // Another stream has the subject.
    [InlineData(400, 10109, true)] // The stream is sealed.
    [InlineData(400, 10002, false)] // The account is out of storage, until messages age.
    [InlineData(409, 10158, false)] // A duplicate still in process, in a stream with replicas.
    [InlineData(429, 10167, false)] // The stream is busy.
    [InlineData(503, 10008, false)] // JetStream is away for a while.
    public void OnlyARefusalThatWouldComeAgainIsForGood(int code, int errorCode, bool forGood) =>
        Assert.Equal(forGood, NatsStreamDispatch.IsRefusedForGood(new NatsJSApiException(new ApiError { Code = code, ErrCode = errorCode, Description = "refused" })));
}
