using Microsoft.Extensions.DependencyInjection;
using PalDDD.Compression;

// T3-06 三算法往返探针。JIT 与 PublishAot 共用同一程序；NativeAOT 下
// 任一算法的原生绑定不可用都会以 FAILED + 非零退出暴露。
var services = new ServiceCollection();
services.AddPalCompression();
services.AddPalCompressionNative();
await using var provider = services.BuildServiceProvider();
var wantedAlgorithms = new HashSet<CompressionAlgorithm>
{
    CompressionAlgorithm.LZ4,
    CompressionAlgorithm.ZStandard,
    CompressionAlgorithm.OpenZL,
};
var compressors = provider.GetServices<ICompressor>()
    .Where(compressor => wantedAlgorithms.Contains(compressor.Algorithm))
    .ToList();
var data = "PalDDD Compression.Native AOT probe payload. "u8.ToArray();

var failures = 0;
void Check(string name, bool condition)
{
    Console.WriteLine($"{(condition ? "OK" : "FAILED")}: {name}");
    if (!condition) failures++;
}

foreach (var compressor in compressors)
{
    var compressed = compressor.Compress(data);
    var restored = compressor.Decompress(compressed.Span);
    Check(
        $"{compressor.Algorithm} round-trip",
        compressed.Length > 0 && restored.AsSpan().SequenceEqual(data));
}

var algorithmNames = compressors
    .Select(compressor => compressor.Algorithm.ToString())
    .OrderBy(static name => name, StringComparer.Ordinal)
    .ToArray();
Check("all three native algorithms registered", algorithmNames.SequenceEqual(["LZ4", "OpenZL", "ZStandard"]));

if (failures != 0)
    Environment.Exit(1);

Console.WriteLine("✅ PalDDD.CompressionNativeAotProbe — all checks passed.");
