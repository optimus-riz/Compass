using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace Compass.Api.Controllers;

/// <summary>
/// Development only: a webhook receiver you can point customers at (http://localhost:5080/dev/webhook-sink)
/// to watch events without building your own endpoint. Disabled outside the Development environment.
/// </summary>
[ApiController]
[Route("dev/webhook-sink")]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class DevWebhookSinkController(IWebHostEnvironment env, ILogger<DevWebhookSinkController> logger) : ControllerBase
{
    private static readonly ConcurrentQueue<object> Received = new();

    [HttpPost]
    public async Task<IActionResult> Receive()
    {
        if (!env.IsDevelopment()) return NotFound();
        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync();
        var evt = new
        {
            receivedAt = DateTimeOffset.UtcNow,
            eventType = Request.Headers["X-Compass-Event"].ToString(),
            signature = Request.Headers["X-Compass-Signature"].ToString(),
            body = JsonDocument.Parse(body).RootElement
        };
        Received.Enqueue(evt);
        while (Received.Count > 100) Received.TryDequeue(out _);
        logger.LogInformation("Dev webhook sink received {Event}", evt.eventType);
        return Ok();
    }

    [HttpGet]
    public IActionResult List() => env.IsDevelopment() ? Ok(Received.Reverse()) : NotFound();
}
