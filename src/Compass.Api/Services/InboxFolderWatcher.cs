using Compass.Api.Configuration;
using Microsoft.Extensions.Options;

namespace Compass.Api.Services;

/// <summary>
/// Optional inbound channel: polls a folder for *.xhe / *.xml envelopes written by an AS4 gateway
/// (for example the storage folder of a stock phase4 server) and processes them like
/// POST /api/v1/network/inbound. Processed files move to "processed/", rejected ones to "rejected/".
/// </summary>
public sealed class InboxFolderWatcher(IServiceScopeFactory scopes, IOptions<CompassOptions> options, ILogger<InboxFolderWatcher> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var folder = options.Value.Inbound.WatchFolder;
        if (string.IsNullOrWhiteSpace(folder)) return;
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        logger.LogInformation("Watching {Folder} for inbound XHE files", folder);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                             .Where(f => f.EndsWith(".xhe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                             .Where(f => !IsInSubfolder(folder, f, "processed") && !IsInSubfolder(folder, f, "rejected"))
                             .Order())
                    await ProcessFileAsync(folder, file);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Inbox folder scan failed");
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.Inbound.WatchIntervalSeconds)), stoppingToken);
        }
    }

    private static bool IsInSubfolder(string root, string file, string sub) =>
        Path.GetRelativePath(root, file).StartsWith(sub + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private async Task ProcessFileAsync(string root, string file)
    {
        // Skip files that are still being written.
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromSeconds(2)) return;

        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(file); }
        catch (IOException) { return; }

        using var scope = scopes.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<InboundProcessor>();
        var result = await processor.ProcessAsync(bytes, new InboundMetadata(null, null, "folder"));
        var target = Path.Combine(root, result.Accepted ? "processed" : "rejected");
        Directory.CreateDirectory(target);
        File.Move(file, Path.Combine(target, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Path.GetFileName(file)}"), overwrite: true);
        logger.LogInformation("Inbox file {File}: accepted={Accepted} inbound={Id}", Path.GetFileName(file), result.Accepted, result.InboundId);
    }
}
