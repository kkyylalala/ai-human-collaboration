# Demo 示例文档

- `requirements-input.docx`：需求导入场景的示例 Word 文档，由文档读取工具通过 `System.IO.Compression` + WordprocessingML 提取正文。

将其他 `.docx` / `.md` / `.txt` 文档放入 Demo 输出目录的 `samples/` 目录，并在任务输入 JSON 的 `filePath` 中使用相对路径（只允许配置的工作根目录内文件）。
