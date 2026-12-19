using System.Net;
using Azure.Communication.Email;
using Azure.Core.Pipeline;
using TradingEngine.Application.Notifications;
using TradingEngine.Infrastructure.Notifications;
using EmailSendResult = TradingEngine.Application.Notifications.EmailSendResult;

namespace TradingEngine.Infrastructure.Tests.Notifications;

[TestFixture]
public sealed class AcsEmailSenderTests
{
    private const string OperationId = "b1c2d3e4-f5a6-4b7c-8d9e-0f1a2b3c4d5e";

    private ScriptedHttpMessageHandler _handler = null!;
    private AcsEmailSender _sender = null!;

    [SetUp]
    public void SetUp()
    {
        _handler = new ScriptedHttpMessageHandler();
        HttpClient httpClient = new(_handler);
        EmailClientOptions options = new()
        {
            Transport = new HttpClientTransport(httpClient),
            Retry = { MaxRetries = 0 }
        };
        EmailClient client = new(
            "endpoint=https://synthetic.communication.azure.com/;" +
            "accesskey=c3ludGhldGljLWtleQ==",
            options);
        _sender = new AcsEmailSender(
            client,
            new EmailNotificationOptions
            {
                ConnectionString = "synthetic",
                SenderAddress = "DoNotReply@synthetic.azurecomm.net",
                RecipientAddresses = ["devnull@synthetic.example"]
            });
    }

    [Test]
    public async Task SendAsync_WhenAccepted_ReturnsPersistedOperationId()
    {
        EnqueueSendAccepted();

        EmailSendResult result = await _sender.SendAsync(
            Email(),
            Guid.Parse(OperationId),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value, Is.EqualTo(new EmailAccepted(OperationId)));
            Assert.That(SendRequestCount(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ProbeLifecycle_WhenRunningThenSucceeded_KeepsPollingWithoutResend()
    {
        EnqueueSendAccepted();
        EnqueueOperationStatus("Running");
        EnqueueOperationStatus("Succeeded");

        EmailSendResult send = await _sender.SendAsync(
            Email(),
            Guid.Parse(OperationId),
            CancellationToken.None);
        EmailOperationProbe running = await _sender.GetOperationStatusAsync(
            OperationId,
            CancellationToken.None);
        EmailOperationProbe succeeded = await _sender.GetOperationStatusAsync(
            OperationId,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(send.Value, Is.EqualTo(new EmailAccepted(OperationId)));
            Assert.That(running.Value, Is.EqualTo(new EmailOperationInFlight("Running")));
            Assert.That(succeeded.Value, Is.EqualTo(new EmailOperationSucceeded("Succeeded")));
            Assert.That(SendRequestCount(), Is.EqualTo(1));
        });
    }

    [TestCase("Failed")]
    [TestCase("Canceled")]
    public async Task ProbeLifecycle_WhenAcceptedThenRejected_ResolvesWithoutResend(string status)
    {
        EnqueueSendAccepted();
        EnqueueOperationStatus(status);

        EmailSendResult send = await _sender.SendAsync(
            Email(),
            Guid.Parse(OperationId),
            CancellationToken.None);
        EmailOperationProbe probe = await _sender.GetOperationStatusAsync(
            OperationId,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(send.Value, Is.EqualTo(new EmailAccepted(OperationId)));
            Assert.That(probe.Value, Is.TypeOf<EmailOperationRejected>());
            Assert.That(SendRequestCount(), Is.EqualTo(1));
        });
    }

    [TestCase(HttpStatusCode.RequestTimeout, typeof(EmailTransientFailure))]
    [TestCase(HttpStatusCode.TooManyRequests, typeof(EmailTransientFailure))]
    [TestCase(HttpStatusCode.BadRequest, typeof(EmailTerminalFailure))]
    [TestCase(HttpStatusCode.ServiceUnavailable, typeof(EmailAmbiguous))]
    public async Task SendAsync_WhenProviderReturnsError_ClassifiesRetrySafety(HttpStatusCode status, Type expected)
    {
        _handler.Enqueue(status, "{}");

        EmailSendResult send = await _sender.SendAsync(Email(), Guid.Parse(OperationId), CancellationToken.None);

        Assert.That(send.Value, Is.TypeOf(expected));
        Assert.That(SendRequestCount(), Is.EqualTo(1));
    }

    [TestCase(HttpStatusCode.NotFound, typeof(EmailOperationUnknown))]
    [TestCase(HttpStatusCode.ServiceUnavailable, typeof(EmailProbeFailed))]
    public async Task GetOperationStatusAsync_WhenProviderReturnsError_DistinguishesUnknownFromProbeFailure(
        HttpStatusCode status,
        Type expected)
    {
        _handler.Enqueue(status, "{}");

        EmailOperationProbe probe = await _sender.GetOperationStatusAsync(OperationId, CancellationToken.None);

        Assert.That(probe.Value, Is.TypeOf(expected));
        Assert.That(SendRequestCount(), Is.Zero);
    }

    private void EnqueueSendAccepted()
    {
        _handler.Enqueue(
            HttpStatusCode.Accepted,
            $"{{\"id\":\"{OperationId}\",\"status\":\"NotStarted\"}}");
    }

    [Test]
    public async Task SendAsync_SnapshotRecipientsAndHtml_UsesSnapshotInsteadOfCurrentRecipientConfiguration()
    {
        EnqueueSendAccepted();
        RecommendationEmail email = new("synthetic report", "plain snapshot", "<p>encoded &amp; safe</p>", ["snapshot@synthetic.example"]);

        await _sender.SendAsync(email, Guid.Parse(OperationId), CancellationToken.None);
        string body = _handler.Bodies.Single();

        Assert.That(body, Does.Contain("snapshot@synthetic.example"));
        Assert.That(body, Does.Not.Contain("devnull@synthetic.example"));
        Assert.That(body, Does.Contain("plain snapshot"));
        Assert.That(body, Does.Contain("html"));
    }

    private void EnqueueOperationStatus(string status)
    {
        _handler.Enqueue(
            HttpStatusCode.OK,
            $"{{\"id\":\"{OperationId}\",\"status\":\"{status}\"}}");
    }

    private int SendRequestCount()
    {
        return _handler.Requests.Count(
            request => request.Method == HttpMethod.Post);
    }

    private static RecommendationEmail Email()
    {
        return new RecommendationEmail(
            "synthetic subject",
            "synthetic body");
    }
}
