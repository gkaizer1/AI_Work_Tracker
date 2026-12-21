using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;

internal static class ReadApi
{
    public static async Task Run(string[] args, BoardTools tools)
    {
        int port = 47831;
        if (args[0] != "--http" || args.Length > 2 || (args.Length == 2 && !ushort.TryParse(args[1], out _)))
        {
            Console.Error.WriteLine("Usage: AIWorkTracker.Mcp.exe [--http [port]]");
            Environment.ExitCode = 2;
            return;
        }
        if (args.Length == 2) port = ushort.Parse(args[1]);

        var token = Environment.GetEnvironmentVariable("AI_WORK_TRACKER_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            Console.WriteLine($"Session token: {token}");
        }

        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        builder.Services.AddRouting();
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (context.Request.Headers.Authorization.ToString() != $"Bearer {token}")
            {
                context.Response.Headers.WWWAuthenticate = "Bearer";
                context.Response.StatusCode = 401;
                return;
            }
            await next();
        });
        app.MapGet("/api/items", (string filter = "active", int limit = 30, int offset = 0) =>
        {
            try { return Results.Ok(tools.List(filter, limit, offset)); }
            catch (McpException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapGet("/api/items/{id}", (string id) =>
        {
            try { return Results.Ok(tools.Get(id)); }
            catch (McpException ex) { return Results.NotFound(new { error = ex.Message }); }
        });
        await app.StartAsync();
        Console.WriteLine(app.Urls.Single());
        await app.WaitForShutdownAsync();
    }
}
