// ─────────────────────────────────────────────────────────────
// 🛡️ ExceptionMiddleware — 全局异常处理（400/404/500 + SourceGen JSON）
// ─────────────────────────────────────────────────────────────
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using PalDDD.Core.Logging;
using System.Diagnostics.CodeAnalysis;

namespace PalDDD.Hosting.AspNetCore;

// ─────────────────────────────────────────────────────────────
// 异常处理中间件
// ─────────────────────────────────────────────────────────────

/// <summary>PalDDD 异常处理中间件 — 将框架异常映射为 ProblemDetails HTTP 响应</summary>
/// <remarks>
/// 注册方式（建议放在中间件管道最前面）：<br/>
/// <c>app.UsePalExceptionHandler();</c>
/// </remarks>
[SuppressMessage("Design", "CA1031:Do not catch general exception types",
    Justification = "顶层 ASP.NET Core 异常中间件需将未预期异常统一映射为 500 响应，故需捕获 Exception 基类。")]
public sealed class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IPalLogger<ExceptionMiddleware> _logger;

    public ExceptionMiddleware(RequestDelegate next, IPalLogger<ExceptionMiddleware> logger)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(logger);

        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (CQRS.PalValidationException ex)
        {
            // P3-SRC-210 修复（对齐 ITM-197 通用段模式）：响应已开始（SSE/流式）后抛出的
            // 验证异常 rethrow 前也须落日志——该路径在日志中不可见（与通用 500 分支分歧）。
            if (context.Response.HasStarted)
            {
                _logger.Warning($"Validation exception after response started: {ex.Message}");
                throw;
            }

            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            var response = ValidationProblemResponseFactory.Create(ex);
            await context.Response.WriteAsJsonAsync(
                response,
                PalAspNetCoreJsonContext.Default.ValidationProblemResponse,
                contentType: ProblemResponseContentType.Value,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (CQRS.HandlerNotFoundException ex)
        {
            // P3-SRC-210 修复（对齐 ITM-197 通用段模式）：HasStarted-rethrow 前落 Warning，
            // 同上——该路径在日志中不可见。
            if (context.Response.HasStarted)
            {
                _logger.Warning($"HandlerNotFound exception after response started: {ex.Message}");
                throw;
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            // P3-SRC-107 修复：detail 收窄为类型级信息——ex.Message 尾部含"请使用
            // AddPalCommandHandler / AddPalQueryHandler 显式注册处理器"式框架内部注册指引，
            // 不应暴露给任意 HTTP 客户端；类型名已足够定位缺失处理器的请求类型。
            // RequestType 为 null（字符串构造路径）时回退通用文案。
            var response = new HandlerNotFoundProblemResponse(
                "https://www.rfc-editor.org/rfc/rfc9110#section-15.5.5",
                "Handler Not Found",
                StatusCodes.Status404NotFound,
                ex.RequestType is { } requestType ? $"Handler not found for {requestType.Name}" : "Handler not found.");
            await context.Response.WriteAsJsonAsync(
                response,
                PalAspNetCoreJsonContext.Default.HandlerNotFoundProblemResponse,
                contentType: ProblemResponseContentType.Value,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex)
        {
            // R12 C-12：请求体超限（Kestrel/宿主 RequestSizeLimit 抛 413）等坏请求
            // 原被通用 catch 改写成 500，客户端错误被计为服务端错误。保留宿主状态码。
            if (context.Response.HasStarted)
            {
                _logger.Warning($"Bad request exception after response started: {ex.Message}");
                throw;
            }

            context.Response.StatusCode = ex.StatusCode;
            // FIX-019（2026-11-08）：泛化消息——ex.Message 含宿主/请求细节（攻击者可控 +
            // 内部信息），入响应构成信息泄露；细节只留 :94 日志。
            var response = ValidationProblemResponseFactory.CreateBadRequest(ex.StatusCode, "Bad request");
            await context.Response.WriteAsJsonAsync(
                response,
                PalAspNetCoreJsonContext.Default.ValidationProblemResponse,
                contentType: ProblemResponseContentType.Value,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            // 请求级超时（CQRS TimeoutBehavior 或 handler 内 WaitAsync）映射为 504——
            // 属于服务端未能及时完成，不是客户端错误，也不应计为 500 内部错误。
            // 超时后原工作可能仍在后台执行（TimeoutBehavior 只放弃等待），故响应已开始
            // 时不能改写状态码，只能落 Warning 后原样传播。
            if (context.Response.HasStarted)
            {
                _logger.Warning($"Timeout exception after response started: {ex.Message}");
                throw;
            }

            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            var response = new GatewayTimeoutProblemResponse(
                "https://www.rfc-editor.org/rfc/rfc9110#section-15.6.5",
                "Gateway Timeout",
                StatusCodes.Status504GatewayTimeout);
            await context.Response.WriteAsJsonAsync(
                response,
                PalAspNetCoreJsonContext.Default.GatewayTimeoutProblemResponse,
                contentType: ProblemResponseContentType.Value,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 请求取消不映射为 500，正常传播以触发 ASP.NET Core 的标准取消处理。
            throw;
        }
        catch (Exception ex)
        {
            // ITM-197 修复（三十轮）：响应已开始（SSE/流式）后抛出的未处理异常也须落日志——
            // 原实现 HasStarted 直接 rethrow 不记录，该路径在日志中不可见（与常规 500 分歧）。
            _logger.Error(ex, "Unhandled exception");
            if (context.Response.HasStarted) throw;

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            var response = new InternalServerErrorProblemResponse(
                "https://www.rfc-editor.org/rfc/rfc9110#section-15.6.1",
                "Internal Server Error",
                StatusCodes.Status500InternalServerError);
            await context.Response.WriteAsJsonAsync(
                response,
                PalAspNetCoreJsonContext.Default.InternalServerErrorProblemResponse,
                contentType: ProblemResponseContentType.Value,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
    }
}

/// <summary>异常处理中间件扩展</summary>
public static class ExceptionMiddlewareExtensions
{
    public static IApplicationBuilder UsePalExceptionHandler(this IApplicationBuilder builder)
        => builder.UseMiddleware<ExceptionMiddleware>();
}
