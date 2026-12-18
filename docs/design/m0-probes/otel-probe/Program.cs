using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

var services = new ServiceCollection();
services.AddLogging();
services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("PalDDD").AddOtlpExporter(o =>
    {
        o.Endpoint = new Uri("http://127.0.0.1:4318");
        o.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf;
    }))
    .WithMetrics(m => m.AddMeter("PalDDD").AddOtlpExporter(o =>
    {
        o.Endpoint = new Uri("http://127.0.0.1:4318");
        o.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf;
    }));

using var sp = services.BuildServiceProvider();
var tracerProvider = sp.GetRequiredService<TracerProvider>();
var meterProvider = sp.GetRequiredService<MeterProvider>();
var listeners = sp.GetServices<IHostedService>().Count();

using var source = new ActivitySource("PalDDD", "0.0.0-probe");
using var activity = source.StartActivity("Probe Activity", ActivityKind.Internal);
activity?.SetTag("pal.probe", "ok");

using var meter = new Meter("PalDDD", "0.0.0-probe");
var counter = meter.CreateCounter<long>("paldd.probe.count");
counter.Add(1);

Console.WriteLine($"OK OpenTelemetry providers initialized, hosted={listeners}");
tracerProvider.Dispose();
meterProvider.Dispose();
Console.WriteLine("=== OTel AOT probe PASSED (shutdown without crash) ===");
