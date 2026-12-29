using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AI.HumanCollaboration.Abstractions.Common;
using AI.HumanCollaboration.Abstractions.Models;

namespace AI.HumanCollaboration.Examples.Tools;

public sealed class DocumentToolOptions
{
    public List<string> AllowedRoots { get; set; } = [];
    public long MaxFileBytes { get; set; } = 10 * 1024 * 1024;
}

/// <summary>
/// Read-only document extraction tool. Only explicit workspace roots are allowed; paths are
/// canonicalized and checked before reading. .docx text is read through WordprocessingML XML.
/// </summary>
public sealed class DocumentReaderTool : ITool
{
    private readonly DocumentToolOptions _options;

    public DocumentReaderTool(DocumentToolOptions options)
    {
        _options = options;
    }

    public string ToolId => "document.read";
    public string Name => "读取需求文档（Word / Markdown / TXT）";
    public string Description => "读取位于允许工作目录内的 .docx、.md 或 .txt 文档并返回提取文本；只读，不修改文件。";
    public ToolPermission Permission => ToolPermission.ReadOnly;
    public string ParametersSchemaJson => """
        {
          "type": "object",
          "required": ["filePath"],
          "properties": {
            "filePath": { "type": "string", "minLength": 1 }
          }
        }
        """;

    public async Task<ToolResult> ExecuteAsync(ToolArguments arguments, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        if (!arguments.Json.TryGetProperty("filePath", out var pathElement) || pathElement.ValueKind != JsonValueKind.String)
        {
            throw new ToolExecutionException("document.read 缺少字符串参数 filePath。");
        }

        var requestedPath = pathElement.GetString() ?? string.Empty;
        var fullPath = ResolveAllowedPath(requestedPath)
            ?? throw new ToolExecutionException($"文档路径不在允许的工作目录内或文件不存在：{requestedPath}");
        var fileInfo = new FileInfo(fullPath);
        if (!fileInfo.Exists)
        {
            throw new ToolExecutionException($"找不到需求文档：{requestedPath}");
        }

        if (fileInfo.Length > _options.MaxFileBytes)
        {
            throw new ToolExecutionException($"需求文档超过最大允许大小 {_options.MaxFileBytes} 字节。");
        }

        var extension = fileInfo.Extension.ToLowerInvariant();
        string content;
        string format;
        try
        {
            switch (extension)
            {
                case ".docx":
                    content = await ReadDocxAsync(fullPath, cancellationToken).ConfigureAwait(false);
                    format = "docx";
                    break;
                case ".txt":
                case ".md":
                case ".markdown":
                    content = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    format = extension.TrimStart('.');
                    break;
                default:
                    throw new ToolExecutionException($"不支持的文档类型：{extension}。首期支持 .docx、.md、.txt。");
            }
        }
        catch (ToolExecutionException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException)
        {
            throw new ToolExecutionException($"读取文档失败：{exception.Message}", exception);
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            throw new ToolExecutionException("文档提取结果为空，无法继续分析。");
        }

        var data = JsonSerializer.SerializeToElement(new
        {
            fileName = fileInfo.Name,
            format,
            content,
            characterCount = content.Length,
            extractedBy = "DocumentReaderTool (read-only)",
        });
        return ToolResult.Succeeded($"已从 {fileInfo.Name} 提取 {content.Length} 个字符（{format}，只读）。", data);
    }

    private string? ResolveAllowedPath(string requestedPath)
    {
        var roots = _options.AllowedRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.GetFullPath(root))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (roots.Length == 0 || string.IsNullOrWhiteSpace(requestedPath) || requestedPath.Contains('\0'))
        {
            return null;
        }

        var candidates = new List<string>();
        if (Path.IsPathRooted(requestedPath))
        {
            candidates.Add(Path.GetFullPath(requestedPath));
        }
        else
        {
            candidates.AddRange(roots.Select(root => Path.GetFullPath(Path.Combine(root, requestedPath))));
        }

        foreach (var candidate in candidates)
        {
            if (!IsUnderRoots(candidate, roots) || !File.Exists(candidate))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    private static bool IsUnderRoots(string fullPath, IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<string> ReadDocxAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var entry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("docx 文件中缺少 word/document.xml。");
        await using var body = entry.Open();
        var document = await XDocument.LoadAsync(body, LoadOptions.PreserveWhitespace, cancellationToken).ConfigureAwait(false);
        XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var builder = new StringBuilder();
        foreach (var paragraph in document.Descendants(word + "p"))
        {
            var line = new StringBuilder();
            foreach (var node in paragraph.Descendants())
            {
                if (node.Name == word + "t")
                {
                    line.Append(node.Value);
                }
                else if (node.Name == word + "tab")
                {
                    line.Append('\t');
                }
                else if (node.Name == word + "br" || node.Name == word + "cr")
                {
                    line.Append('\n');
                }
            }

            builder.AppendLine(line.ToString());
        }

        return builder.ToString().Trim();
    }
}
