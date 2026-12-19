using System.Net;
using Breeze.AspNetCore;
using Breeze.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using TempHire.Model;

namespace TempHire.Server.Controllers;

/// <summary>
/// Turns an action's exception into the error response the Breeze client understands, with Breeze's
/// <see cref="GlobalExceptionFilter"/>, and adds what that leaves to the application:
/// <list type="bullet">
///   <item>The status of exceptions Breeze doesn't know (<see cref="StatusCodeFor"/>).</item>
///   <item>
///     The log: an exception a filter has answered is not logged by ASP.NET Core.
///   </item>
///   <item>
///     Outside development, a general text in place of the message of an exception that wasn't
///     written for the client.  A database's, for one, names tables, constraints and key values.
///   </item>
/// </list>
/// </summary>
public sealed class ApiExceptionFilter(IHostEnvironment environment, ILogger<ApiExceptionFilter> logger) : IExceptionFilter
{
    /// <summary>What the client is told about a failure on the server.</summary>
    internal const string ServerErrorDetail = "An unexpected error occurred on the server.";

    /// <summary>What the client is told when the database refuses a save and no rule says why.</summary>
    internal const string ConflictDetail = "The changes conflict with the data in the database, so nothing was saved.";

    private static readonly GlobalExceptionFilter Breeze = new() { StatusCodeForException = StatusCodeFor };

    /// <summary>
    /// A save the user may not make answers 403: one by a user who is not an editor, or one that
    /// touches another tenant's row (<see cref="TenantAccessException"/>).  Both are
    /// <see cref="NotPermittedException"/>s.  One that SQL Server refuses because of a unique,
    /// foreign key or check constraint answers 409.  Null leaves the status to Breeze: the
    /// exception's own for an <see cref="EntityErrorsException"/>, 400 for a save bundle that can't
    /// be read (<see cref="UnreadableSaveBundleException"/>), 500 for anything else.
    /// </summary>
    private static HttpStatusCode? StatusCodeFor(Exception exception) =>
        exception.GetBaseException() is NotPermittedException
            ? HttpStatusCode.Forbidden
            : DbExceptionMappers.SqlServer(exception);

    public void OnException(ExceptionContext context)
    {
        Breeze.OnException(context);

        // These say what is wrong with the request, in words meant for the client.
        if (context.Exception is EntityErrorsException or UnreadableSaveBundleException
            || context.Exception.GetBaseException() is NotPermittedException)
        {
            return;
        }

        // The client hung up: nobody reads the response, and nothing is wrong with the server.
        if (context.Exception is OperationCanceledException && context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return;
        }

        var error = (ErrorDto)((ObjectResult)context.Result!).Value!;
        logger.Log(error.Status >= 500 ? LogLevel.Error : LogLevel.Warning, context.Exception,
            "{Method} {Path} failed with status {Status}", context.HttpContext.Request.Method, context.HttpContext.Request.Path, error.Status);

        if (!environment.IsDevelopment())
        {
            error.Detail = error.Status == StatusCodes.Status409Conflict ? ConflictDetail : ServerErrorDetail;
            // What Breeze clients before 3.0 read; null if Breeze is set not to send it.
            error.Message = error.Message is null ? null : error.Detail;
        }
    }
}
