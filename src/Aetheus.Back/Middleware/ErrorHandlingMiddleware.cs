// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text.Json;

namespace Aetheus.Back.Middleware;

public sealed class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (NotFoundException ex)
        {
            await WriteErrorAsync(context, HttpStatusCode.NotFound, ex.Message);
        }
        catch (BadRequestException ex)
        {
            await WriteErrorAsync(context, HttpStatusCode.BadRequest, ex.Message, ex.Problems, ex.Code);
        }
        catch (ConflictException ex)
        {
            await WriteErrorAsync(context, HttpStatusCode.Conflict, ex.Message, code: ex.Code);
        }
        catch (ForbiddenException ex)
        {
            await WriteErrorAsync(context, HttpStatusCode.Forbidden, ex.Message, code: ex.Code);
        }
        catch (GitCommandFailedException ex)
        {
            // Git gave no answer (timeout, missing repository directory, unexpected exit): a server error, never a 404. The
            // error output stays in the log (it can name server paths); the client gets the correlation id.
            logger.LogWarning("git {Operation} failed for {Method} {Path}: exit code {ExitCode}, error output {GitError}",
                ex.Operation, context.Request.Method, context.Request.Path, ex.ExitCode, ex.Error);
            await WriteErrorAsync(context, HttpStatusCode.InternalServerError,
                "The repository could not be read by git; the commit may exist, try again.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = 499; // Client Closed Request
        }
        catch (BadHttpRequestException ex)
        {
            // Kestrel uses BadHttpRequestException for protocol failures such as an exceeded
            // endpoint body limit. Preserve its explicit 4xx status instead of hiding it as 500.
            await WriteErrorAsync(context, (HttpStatusCode)ex.StatusCode, ex.Message);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
        {
            SqlState: Npgsql.PostgresErrorCodes.UniqueViolation or Npgsql.PostgresErrorCodes.SerializationFailure
        })
        {
            // RBAC audit, finding 10: two requests writing the same row at once lose a race, not the
            // server. The later one gets a 409 it can retry; the constraint name stays in the log only.
            logger.LogWarning(ex, "Concurrent write conflict for {Method} {Path}", context.Request.Method, context.Request.Path);
            await WriteErrorAsync(context, HttpStatusCode.Conflict,
                "This change conflicts with another one made at the same time; reload and try again.");
        }
        catch (Exception ex) when (DatabaseUnavailability.Is(ex))
        {
            logger.LogError(ex, "Database unavailable for {Method} {Path}", context.Request.Method, context.Request.Path);
            context.Response.Headers.RetryAfter = DatabaseUnavailability.RetryAfterSeconds;
            await WriteErrorAsync(context, HttpStatusCode.ServiceUnavailable,
                "The database cannot be reached at the moment. Try again shortly.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception for {Method} {Path}", context.Request.Method, context.Request.Path);
            await WriteErrorAsync(context, HttpStatusCode.InternalServerError, "An unexpected error occurred.");
        }
    }

    /// <summary>Retain the refusal reason for RequestErrorLoggingMiddleware so request logs explain
    /// the status.</summary>
    public const string ErrorReasonItem = "Aetheus.ErrorReason";

    /// <summary>Retain the refusal's <see cref="ApiError.Code"/>, when it has one, so RequestErrorLoggingMiddleware can tell
    /// an expected refusal from a fault.</summary>
    public const string ErrorCodeItem = "Aetheus.ErrorCode";

    private static async Task WriteErrorAsync(
        HttpContext context, HttpStatusCode statusCode, string message, IReadOnlyList<ProblemDto>? problems = null,
        string? code = null)
    {
        context.Items[ErrorReasonItem] = message;
        if (code is not null)
            context.Items[ErrorCodeItem] = code;
        context.Response.StatusCode = (int)statusCode;
        context.Response.ContentType = "application/json";
        var error = new ApiError
        {
            Message = message,
            CorrelationId = context.TraceIdentifier,
            Code = code,
            Problems = problems is null ? null : [.. problems]
        };
        await context.Response.WriteAsync(JsonSerializer.Serialize(error, JsonOptions));
    }
}
