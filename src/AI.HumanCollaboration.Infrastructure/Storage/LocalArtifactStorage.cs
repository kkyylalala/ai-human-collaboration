using System.Text;
using AI.HumanCollaboration.Abstractions.Contracts;

namespace AI.HumanCollaboration.Infrastructure.Storage;

/// <summary>Stores file artifacts under a configured root and rejects path traversal.</summary>
public sealed class LocalArtifactStorage : IArtifactStorage
{
    private readonly string _root;

    public LocalArtifactStorage(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("成果存储目录不能为空。", nameof(root));
        }

        _root = Path.GetFullPath(root);
    }

    public string Root => _root;

    public async Task<string> SaveTextAsync(Guid taskId, Guid artifactId, string fileName, string content, CancellationToken cancellationToken = default)
    {
        var safeName = SanitizeFileName(fileName);
        var directory = Path.Combine(_root, taskId.ToString("N"), artifactId.ToString("N"));
        Directory.CreateDirectory(directory);
        var fullPath = Path.Combine(directory, safeName);
        if (!IsUnderRoot(fullPath))
        {
            throw new InvalidOperationException("成果路径必须位于配置的成果存储目录内。");
        }

        await File.WriteAllTextAsync(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
        return $"{taskId:N}/{artifactId:N}/{safeName}";
    }

    public async Task<string?> ReadTextAsync(string storageReference, CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(storageReference);
        return path is not null && File.Exists(path)
            ? await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public string? ResolvePath(string storageReference)
    {
        if (string.IsNullOrWhiteSpace(storageReference) || Path.IsPathRooted(storageReference))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(Path.Combine(_root, storageReference.Replace('/', Path.DirectorySeparatorChar)));
        return IsUnderRoot(fullPath) ? fullPath : null;
    }

    private bool IsUnderRoot(string fullPath)
    {
        var normalizedRoot = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeFileName(string? fileName)
    {
        var source = string.IsNullOrWhiteSpace(fileName) ? "artifact.txt" : fileName!;
        var name = Path.GetFileName(source);
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '_');
        }

        name = name.Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(name) ? "artifact.txt" : name;
    }
}
