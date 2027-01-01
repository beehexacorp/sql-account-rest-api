using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using SqlAccountRestAPI.Middleware;

namespace SqlAccountRestAPI.Tests;

/// <summary>The request log must never carry the SQL Account password sent to /api/app/login.</summary>
[Collection("Static Serilog logger")]
public class RequestLoggingTests : IDisposable
{
    private sealed class Capture : ILogEventSink
    {
        public List<string> Lines { get; } = new();
        public void Emit(LogEvent logEvent) { lock (Lines) Lines.Add(logEvent.RenderMessage()); }
    }

    private const string Secret = "s3cr3t-Pa55";
    private readonly Capture _capture = new();
    private readonly ILogger _previous = Log.Logger;

    public RequestLoggingTests() =>
        Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(_capture).CreateLogger();

    public void Dispose() => Log.Logger = _previous;

    private string All { get { lock (_capture.Lines) return string.Join("\n", _capture.Lines); } }

    /// <summary>Runs the middleware; the "action" reads the request body as the controller would.</summary>
    private async Task<string> Send(string path, string body, string query = "", string pathBase = "", string method = "POST")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.PathBase = pathBase;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Request.ContentType = "application/json";
        context.Response.Body = new MemoryStream();
        string received = "";
        var middleware = new RequestResponseLoggingMiddleware(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            received = await reader.ReadToEndAsync();
            await ctx.Response.WriteAsync("{\"ok\":true}");
        }, NullLogger<RequestResponseLoggingMiddleware>.Instance);
        await middleware.Invoke(context);
        return received;
    }

    private static string LoginBody => "{\"username\":\"user\",\"password\":\"" + Secret + "\"}";

    [Fact]
    public async Task Login_BodyAndQueryAreNotLogged_AndTheActionStillGetsTheBody()
    {
        var received = await Send("/api/app/login", LoginBody, "?password=" + Secret);
        Assert.Equal(LoginBody, received);
        Assert.DoesNotContain(Secret, All);
        Assert.Contains("Query: [not logged]", All);
        Assert.Contains("Body: [not logged]", All);
        Assert.Contains("Path: /api/app/login", All);
        Assert.Contains("Response Body: {\"ok\":true}", All);    // the response log stays as it is
    }

    [Theory]
    [InlineData("/api/app/login/", "", "POST")]
    [InlineData("/API/App/LOGIN", "", "POST")]
    [InlineData("/api/app/login", "/sqlaccount", "PUT")]
    [InlineData("/sqlaccount/api/app/login/", "", "GET")]
    public async Task Login_OtherSpellingsAndBases_AreNotLogged(string path, string pathBase, string method)
    {
        var received = await Send(path, LoginBody, "?p=" + Secret, pathBase, method);
        Assert.Equal(LoginBody, received);
        Assert.DoesNotContain(Secret, All);
    }

    [Fact]
    public async Task OtherPath_IsLoggedAsToday()
    {
        var body = "{\"code\":\"" + Secret + "\"}";
        var received = await Send("/api/customer", body, "?x=1");
        Assert.Equal(body, received);
        Assert.Contains("Query: ?x=1", All);
        Assert.Contains("Body: " + body, All);
    }
}
