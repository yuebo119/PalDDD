using System.Text.Json.Serialization;

namespace PalDDD.Hosting.AspNetCore;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PalHealthResponse))]
[JsonSerializable(typeof(ValidationProblemResponse))]
[JsonSerializable(typeof(HandlerNotFoundProblemResponse))]
[JsonSerializable(typeof(InternalServerErrorProblemResponse))]
[JsonSerializable(typeof(GatewayTimeoutProblemResponse))]
internal sealed partial class PalAspNetCoreJsonContext : JsonSerializerContext;

/// <summary>
/// T2-07（2026-12-13）：错误响应的媒体类型——RFC 7807 problem 响应应为
/// <c>application/problem+json</c>（此前所有错误体用 <c>application/json</c>，
/// 客户端无法按媒体类型区分成功与问题响应）。健康检查等 200 响应不在此列。
/// </summary>
internal static class ProblemResponseContentType
{
    public const string Value = "application/problem+json";
}

internal sealed record PalHealthResponse(
    string Status,
    DateTimeOffset Timestamp,
    double TotalDurationMs,
    PalHealthComponent[] Components);

internal sealed record PalHealthComponent(
    string Name,
    string Status,
    string? Description,
    double DurationMs,
    string[] Tags);

internal sealed record ValidationProblemResponse(
    string Type,
    string Title,
    int Status,
    ValidationProblemError[] Errors);

internal sealed record ValidationProblemError(string Property, string Message);

internal sealed record HandlerNotFoundProblemResponse(
    string Type,
    string Title,
    int Status,
    string Detail);

internal sealed record InternalServerErrorProblemResponse(
    string Type,
    string Title,
    int Status);

internal sealed record GatewayTimeoutProblemResponse(
    string Type,
    string Title,
    int Status);
