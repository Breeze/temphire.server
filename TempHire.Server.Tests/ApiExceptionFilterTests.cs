using System.Net;
using Breeze.AspNetCore;
using Breeze.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TempHire.Model;
using TempHire.Server.Controllers;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// The error responses (<see cref="ApiExceptionFilter"/>): their status, what they tell the client
/// and what only the log gets.
/// </summary>
public sealed class ApiExceptionFilterTests(SqlServerDatabase sqlServer) : IClassFixture<SqlServerDatabase>
{
    private const string Internals = "Cannot insert duplicate key in object 'dbo.Skills'.";

    [Fact]
    public void AnUnexpectedErrorsTextIsLoggedAndNotSent()
    {
        var exception = new InvalidOperationException("Failed.", new InvalidOperationException(Internals));

        var (error, log) = Handle(exception, Environments.Production);

        Assert.Equal(500, error.Status);
        Assert.Equal((ApiExceptionFilter.ServerErrorDetail, ApiExceptionFilter.ServerErrorDetail), (error.Detail, error.Message));
        Assert.DoesNotContain("dbo", error.ToString());
        Assert.Equal((LogLevel.Error, exception), Assert.Single(log));
    }

    [Fact]
    public void InDevelopmentTheTextIsSentToo()
    {
        var (error, log) = Handle(new InvalidOperationException(Internals), Environments.Development);

        Assert.Equal((Internals, Internals), (error.Detail, error.Message));
        Assert.Single(log);
    }

    public static TheoryData<Exception, int> WrittenForTheClient => new()
    {
        { new EntityErrorsException("Required", [new EntityError { ErrorMessage = "Required" }]), 403 },
        { new EntityErrorsException("Required", []) { StatusCode = HttpStatusCode.Conflict }, 409 },
        { new NotPermittedException("Required"), 403 },
        { new TenantAccessException("Required"), 403 },
    };

    [Theory]
    [MemberData(nameof(WrittenForTheClient))]
    public void AMessageWrittenForTheClientIsSent(Exception exception, int status)
    {
        var (error, log) = Handle(exception, Environments.Production);

        Assert.Equal((status, "Required"), (error.Status, error.Detail));
        Assert.Empty(log);
    }

    /// <summary>.NET's own "access denied" names the file: a failure of the server, not a 403.</summary>
    [Fact]
    public void AFileTheServerMayNotOpenDoesNotShowItsPath()
    {
        var exception = new UnauthorizedAccessException(@"Access to the path 'C:\secret\keys.pfx' is denied.");

        var (error, log) = Handle(exception, Environments.Production);

        Assert.Equal((500, ApiExceptionFilter.ServerErrorDetail), (error.Status, error.Detail));
        Assert.DoesNotContain("secret", error.ToString());
        Assert.Equal((LogLevel.Error, exception), Assert.Single(log));
    }

    [Fact]
    public void ARequestTheClientCancelledIsNotLogged()
    {
        var (_, log) = Handle(new OperationCanceledException(), Environments.Production, new CancellationToken(canceled: true));

        Assert.Empty(log);
    }

    /// <summary>
    /// With SQL Server's own exception, which only it can make: here, for a skill of a resource that
    /// isn't there.
    /// </summary>
    [SqlServerFact]
    public async Task AConstraintOfTheDatabaseIsAConflict()
    {
        using var db = sqlServer.NewContext(sqlServer.NewTenant());
        db.Add(new Skill { Id = Guid.NewGuid(), StaffingResourceId = Guid.NewGuid(), Description = "SQL" });
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());

        var (error, log) = Handle(exception, Environments.Production);

        Assert.Equal((409, ApiExceptionFilter.ConflictDetail), (error.Status, error.Detail));
        Assert.DoesNotContain("dbo", error.ToString());
        Assert.Equal((LogLevel.Warning, exception), Assert.Single(log));
    }

    private static (ErrorDto Error, List<(LogLevel, Exception)> Log) Handle(
        Exception exception, string environment, CancellationToken requestAborted = default)
    {
        var log = new RecordingLogger();
        var http = new DefaultHttpContext { RequestAborted = requestAborted };
        var context = new ExceptionContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []) { Exception = exception };

        new ApiExceptionFilter(new Host { EnvironmentName = environment }, log).OnException(context);

        var result = Assert.IsType<ObjectResult>(context.Result);
        var error = Assert.IsType<ErrorDto>(result.Value);
        Assert.Equal(result.StatusCode, error.Status);
        return (error, log.Entries);
    }

    private sealed class RecordingLogger : ILogger<ApiExceptionFilter>
    {
        public List<(LogLevel, Exception)> Entries { get; } = [];
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
            Entries.Add((logLevel, exception));
    }

    private sealed class Host : IHostEnvironment
    {
        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; }
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }
}
