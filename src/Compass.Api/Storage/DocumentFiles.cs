namespace Compass.Api.Storage;

/// <summary>
/// Raw documents (UBL, XHE envelopes) kept as files under "{DataDirectory}/documents", whichever storage
/// provider holds the records. Documents can be tens of MB, so they stay out of the database.
/// </summary>
public sealed class DocumentFiles
{
    private readonly string _dir;

    public DocumentFiles(string dataDirectory)
    {
        _dir = Path.Combine(Path.GetFullPath(dataDirectory), "documents");
        Directory.CreateDirectory(_dir);
    }

    public Task SaveAsync(string key, byte[] content) => File.WriteAllBytesAsync(PathOf(key), content);

    public async Task<byte[]?> ReadAsync(string key)
    {
        var path = PathOf(key);
        return File.Exists(path) ? await File.ReadAllBytesAsync(path) : null;
    }

    private string PathOf(string key)
    {
        if (key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || key.Contains(".."))
            throw new ArgumentException("Invalid document key.", nameof(key));
        return Path.Combine(_dir, key);
    }
}
