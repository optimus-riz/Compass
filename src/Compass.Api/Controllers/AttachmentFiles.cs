using Compass.Api.Storage;
using Compass.Api.Ubl;
using Compass.Api.Xhe;
using Microsoft.AspNetCore.Mvc;

namespace Compass.Api.Controllers;

/// <summary>Reads the attachments of a stored (sent or received) message from its XHE envelope.</summary>
internal static class AttachmentFiles
{
    /// <summary>All attachments of message <paramref name="id"/>, or null when its envelope is not stored.</summary>
    public static async Task<List<FoundAttachment>?> FindAsync(ICompassStore store, string id)
    {
        var bytes = await store.ReadDocumentAsync($"{id}.xhe.xml");
        if (bytes is null) return null;
        var envelope = XheSerializer.Parse(XheSerializer.ParseXml(bytes));
        return Attachments.Find(envelope.Principal.XmlContent, envelope);
    }

    public static IActionResult Download(List<FoundAttachment>? found, int index, ControllerBase controller)
    {
        var a = found?.FirstOrDefault(f => f.Index == index);
        if (a is null) return controller.NotFound(new { error = $"No attachment {index}." });
        if (a.ExternalUrl is not null)
            return controller.Conflict(new { error = "This attachment is a link, not a file.", externalUrl = a.ExternalUrl });
        if (a.Content is null)
            return controller.Conflict(new { error = "The attachment could not be read (encrypted payload or invalid base64)." });
        return controller.File(a.Content, a.MimeType, a.FileName);
    }
}
