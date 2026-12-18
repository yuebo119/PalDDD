using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

var url = args.Length > 0 ? args[0] : "nats://127.0.0.1:4222";
await using var nc = new NatsConnection(new NatsOpts { Url = url });
await nc.ConnectAsync();
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

var coreReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var coreTask = Task.Run(async () =>
{
    await foreach (var msg in nc.SubscribeAsync<string>("palddd.m0.probe", cancellationToken: cts.Token))
    {
        if (msg.Data != "hello-nats")
            throw new InvalidOperationException($"Unexpected core message: {msg.Data}");
        coreReceived.TrySetResult(true);
        break;
    }
}, cts.Token);
await Task.Delay(200, cts.Token);
await nc.PublishAsync("palddd.m0.probe", "hello-nats", cancellationToken: cts.Token);
if (!await coreReceived.Task.WaitAsync(cts.Token))
    throw new InvalidOperationException("Core NATS message not received");
Console.WriteLine("OK NATS core pub/sub");
await coreTask.WaitAsync(cts.Token);

var js = new NatsJSContext(nc);
const string streamName = "PALDDD_M0";
const string subject = "palddd.m0.stream";
try
{
    await js.CreateStreamAsync(new StreamConfig { Name = streamName, Subjects = [subject] }, cts.Token);
}
catch
{
    // reused server may already have the stream
}
var ack = await js.PublishAsync(subject, "hello-jetstream", cancellationToken: cts.Token);
ack.EnsureSuccess();
Console.WriteLine("OK NATS JetStream publish");

var consumer = await js.CreateOrUpdateConsumerAsync(streamName,
    new ConsumerConfig { Name = "m0-probe", FilterSubject = subject, AckPolicy = ConsumerConfigAckPolicy.Explicit },
    cts.Token);
var gotJs = false;
await foreach (var msg in consumer.FetchAsync<string>(
    new NatsJSFetchOpts { MaxMsgs = 1, Expires = TimeSpan.FromSeconds(10) }, cancellationToken: cts.Token))
{
    await msg.AckAsync(cancellationToken: cts.Token);
    if (msg.Data != "hello-jetstream")
        throw new InvalidOperationException($"Unexpected JS message: {msg.Data}");
    gotJs = true;
    Console.WriteLine("OK NATS JetStream fetch/ack");
    break;
}
if (!gotJs)
    throw new InvalidOperationException("JetStream message not received");

Console.WriteLine("=== NATS AOT probe PASSED ===");
