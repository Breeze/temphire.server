using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TempHire.Server.Agent;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>What <see cref="ChatClientFactory"/> sends to the model, with a stand-in for Ollama.</summary>
public sealed class ChatClientFactoryTests
{
    /// <summary>
    /// Without it, Ollama picks a window by the GPU's memory and drops what doesn't fit.  Checked in
    /// the request itself, since the option only counts if OllamaSharp passes it on.
    /// </summary>
    [Fact]
    public async Task The_context_length_is_sent_to_Ollama()
    {
        JsonDocument sent = null;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        await using var ollama = builder.Build();
        ollama.Urls.Add("http://127.0.0.1:0");
        ollama.MapPost("/api/chat", async (HttpRequest request) =>
        {
            sent = await JsonDocument.ParseAsync(request.Body);
            return Results.Text(
                """{"model":"test","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Hi"},"done":true,"done_reason":"stop"}""" + "\n",
                "application/x-ndjson");
        });
        await ollama.StartAsync();

        using var factory = new ChatClientFactory(Options.Create(new AgentOptions
        {
            Provider = "Ollama",
            Ollama = new OllamaOptions { Endpoint = ollama.Urls.Single(), Model = "test", ContextLength = 12345 }
        }));

        await foreach (var _ in factory.Client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Hello")], factory.OptionsFor([])))
        {
        }

        Assert.NotNull(sent);
        Assert.Equal(12345, sent.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
    }
}
