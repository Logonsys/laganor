using Laganor.Persistence;
using Microsoft.AspNetCore.Diagnostics;

namespace Laganor.Server.Api;

public sealed partial class ApiExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ApiExceptionMiddleware> _logger;

    public ApiExceptionMiddleware(RequestDelegate next, ILogger<ApiExceptionMiddleware> logger)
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
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = 499;
            }
        }
        catch (ApiException ex)
        {
            await ApiProblems.WriteAsync(context, ex).ConfigureAwait(false);
        }
        catch (Exception ex) when (DomainErrors.Translate(ex) is { } translated)
        {
            await ApiProblems.WriteAsync(context, translated).ConfigureAwait(false);
        }
        catch (PersistenceValidationException ex)
        {
            await ApiProblems.WriteAsync(context, StatusCodes.Status400BadRequest, ApiCodes.ValidationFailed, ex.Errors.Select(e => (e.Field, e.Code)))
                .ConfigureAwait(false);
        }
        catch (PersistenceException ex)
        {
            var (status, code) = ApiProblems.Map(ex);
            if (status >= StatusCodes.Status500InternalServerError)
            {
                LogFailed(ex, context.Request.Method, context.Request.Path);
            }

            await ApiProblems.WriteAsync(context, status, code).ConfigureAwait(false);
        }
        catch (BadHttpRequestException ex)
        {
            var (status, code) = ex.StatusCode switch
            {
                StatusCodes.Status415UnsupportedMediaType => (StatusCodes.Status415UnsupportedMediaType, ApiCodes.UnsupportedMediaType),
                StatusCodes.Status413PayloadTooLarge => (StatusCodes.Status413PayloadTooLarge, ApiCodes.RequestTooLarge),
                _ => (StatusCodes.Status400BadRequest, ApiCodes.RequestBodyInvalid),
            };
            await ApiProblems.WriteAsync(context, status, code).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogFailed(ex, context.Request.Method, context.Request.Path);
            await ApiProblems.WriteAsync(context, StatusCodes.Status500InternalServerError, ApiCodes.InternalError).ConfigureAwait(false);
        }
    }

    public static Task WriteStatusCodeProblemAsync(StatusCodeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var http = context.HttpContext;
        var code = http.Response.StatusCode switch
        {
            StatusCodes.Status404NotFound => ApiCodes.NotFound,
            StatusCodes.Status405MethodNotAllowed => ApiCodes.MethodNotAllowed,
            StatusCodes.Status415UnsupportedMediaType => ApiCodes.UnsupportedMediaType,
            StatusCodes.Status413PayloadTooLarge => ApiCodes.RequestTooLarge,
            StatusCodes.Status429TooManyRequests => ApiCodes.RateLimited,
            StatusCodes.Status401Unauthorized => ApiCodes.AuthenticationRequired,
            StatusCodes.Status403Forbidden => ApiCodes.Forbidden,
            >= 500 => ApiCodes.InternalError,
            _ => ApiCodes.RequestInvalid,
        };
        return ApiProblems.WriteAsync(http, http.Response.StatusCode, code);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The request {Method} {Path} failed.")]
    private partial void LogFailed(Exception exception, string method, string path);
}
