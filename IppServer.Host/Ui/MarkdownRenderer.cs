using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace IppServer.Host.Ui
{
    /// <summary>
    /// 极简 Markdown → HTML 转换器（零依赖）。
    ///
    /// 只覆盖本项目文档用到的语法：标题、段落、有序/无序列表、代码块、行内代码、
    /// 粗体、链接、表格、引用、分隔线。
    /// 之所以不用第三方库：Markdig 等会把 NETStandard.Library 重新拖回来（上百个 DLL），
    /// 与本项目"干净部署"的目标冲突。
    /// </summary>
    internal static class MarkdownRenderer
    {
        private sealed class Heading
        {
            public string Id;
            public string Text;
        }

        public static string ToHtml(string markdown)
        {
            var headings = new List<Heading>();
            var body = RenderBody(markdown ?? string.Empty, headings);
            body = ResolveAnchorLinks(body, headings);

            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html lang=\"zh-cn\"><head><meta charset=\"utf-8\"/>");
            sb.Append("<meta http-equiv=\"X-UA-Compatible\" content=\"IE=edge\"/>");
            sb.Append("<style>").Append(Css).Append("</style>");
            sb.Append("</head><body><div class=\"doc\">");
            sb.Append(body);
            sb.Append("</div></body></html>");
            return sb.ToString();
        }

        // ---------------- 块级语法 ----------------

        private static string RenderBody(string markdown, List<Heading> headings)
        {
            var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var sb = new StringBuilder();

            var inCodeBlock = false;
            var codeBuffer = new StringBuilder();
            var codeLanguage = string.Empty;

            var paragraphBuffer = new List<string>();
            var listKind = string.Empty;          // "ul" / "ol" / ""
            var inBlockquote = false;

            void FlushParagraph()
            {
                if (paragraphBuffer.Count == 0)
                {
                    return;
                }

                sb.Append("<p>").Append(Inline(string.Join(" ", paragraphBuffer))).Append("</p>\n");
                paragraphBuffer.Clear();
            }

            void CloseList()
            {
                if (!string.IsNullOrEmpty(listKind))
                {
                    sb.Append("</").Append(listKind).Append(">\n");
                    listKind = string.Empty;
                }
            }

            void CloseBlockquote()
            {
                if (inBlockquote)
                {
                    sb.Append("</blockquote>\n");
                    inBlockquote = false;
                }
            }

            void FlushAll()
            {
                FlushParagraph();
                CloseList();
                CloseBlockquote();
            }

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var trimmed = line.Trim();

                // 代码块开关
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    if (!inCodeBlock)
                    {
                        FlushAll();
                        inCodeBlock = true;
                        codeLanguage = trimmed.Substring(3).Trim();
                        codeBuffer.Clear();
                    }
                    else
                    {
                        inCodeBlock = false;
                        sb.Append("<pre><code");
                        if (!string.IsNullOrEmpty(codeLanguage))
                        {
                            sb.Append(" class=\"lang-").Append(Escape(codeLanguage)).Append('"');
                        }
                        sb.Append('>').Append(Escape(codeBuffer.ToString().TrimEnd('\n'))).Append("</code></pre>\n");
                        codeBuffer.Clear();
                        codeLanguage = string.Empty;
                    }

                    continue;
                }

                if (inCodeBlock)
                {
                    codeBuffer.Append(line).Append('\n');
                    continue;
                }

                // 空行
                if (trimmed.Length == 0)
                {
                    FlushAll();
                    continue;
                }

                // 分隔线
                if (Regex.IsMatch(trimmed, @"^(\-{3,}|\*{3,}|_{3,})$"))
                {
                    FlushAll();
                    sb.Append("<hr/>\n");
                    continue;
                }

                // 标题
                var headingMatch = Regex.Match(line, @"^(#{1,6})\s+(.*)$");
                if (headingMatch.Success)
                {
                    FlushAll();
                    var level = headingMatch.Groups[1].Value.Length;
                    var text = headingMatch.Groups[2].Value.Trim().TrimEnd('#').Trim();
                    var id = "sec-" + (headings.Count + 1);
                    headings.Add(new Heading { Id = id, Text = StripInline(text) });
                    sb.Append("<h").Append(level).Append(" id=\"").Append(id).Append("\">")
                      .Append(Inline(text))
                      .Append("</h").Append(level).Append(">\n");
                    continue;
                }

                // 表格：当前行以 | 开头，且下一行是分隔行
                if (trimmed.StartsWith("|", StringComparison.Ordinal) && i + 1 < lines.Length
                    && Regex.IsMatch(lines[i + 1].Trim(), @"^\|?[\s:\-|]+\|?$"))
                {
                    FlushAll();
                    i = RenderTable(lines, i, sb);
                    continue;
                }

                // 引用
                if (trimmed.StartsWith(">", StringComparison.Ordinal))
                {
                    FlushParagraph();
                    CloseList();
                    if (!inBlockquote)
                    {
                        sb.Append("<blockquote>\n");
                        inBlockquote = true;
                    }

                    sb.Append("<p>").Append(Inline(trimmed.TrimStart('>').Trim())).Append("</p>\n");
                    continue;
                }

                CloseBlockquote();

                // 列表
                var unordered = Regex.Match(line, @"^\s*[-*+]\s+(.*)$");
                var ordered = Regex.Match(line, @"^\s*\d+[.)]\s+(.*)$");

                if (unordered.Success || ordered.Success)
                {
                    FlushParagraph();
                    var kind = unordered.Success ? "ul" : "ol";
                    if (listKind != kind)
                    {
                        CloseList();
                        sb.Append('<').Append(kind).Append(">\n");
                        listKind = kind;
                    }

                    var content = unordered.Success ? unordered.Groups[1].Value : ordered.Groups[1].Value;
                    sb.Append("<li>").Append(Inline(content)).Append("</li>\n");
                    continue;
                }

                CloseList();

                // 普通段落
                paragraphBuffer.Add(trimmed);
            }

            if (inCodeBlock && codeBuffer.Length > 0)
            {
                sb.Append("<pre><code>").Append(Escape(codeBuffer.ToString())).Append("</code></pre>\n");
            }

            FlushAll();
            return sb.ToString();
        }

        private static int RenderTable(string[] lines, int startIndex, StringBuilder sb)
        {
            var header = SplitRow(lines[startIndex]);
            var alignments = SplitRow(lines[startIndex + 1])
                .Select(cell => cell.Trim())
                .Select(cell =>
                {
                    var left = cell.StartsWith(":");
                    var right = cell.EndsWith(":");
                    if (left && right) { return "center"; }
                    if (right) { return "right"; }
                    if (left) { return "left"; }
                    return string.Empty;
                })
                .ToList();

            sb.Append("<table><thead><tr>");
            for (var c = 0; c < header.Count; c++)
            {
                var style = c < alignments.Count && !string.IsNullOrEmpty(alignments[c])
                    ? $" style=\"text-align:{alignments[c]}\""
                    : string.Empty;
                sb.Append("<th").Append(style).Append('>').Append(Inline(header[c].Trim())).Append("</th>");
            }
            sb.Append("</tr></thead><tbody>");

            var index = startIndex + 2;
            while (index < lines.Length && lines[index].Trim().StartsWith("|", StringComparison.Ordinal))
            {
                var cells = SplitRow(lines[index]);
                sb.Append("<tr>");
                for (var c = 0; c < header.Count; c++)
                {
                    var style = c < alignments.Count && !string.IsNullOrEmpty(alignments[c])
                        ? $" style=\"text-align:{alignments[c]}\""
                        : string.Empty;
                    var value = c < cells.Count ? cells[c].Trim() : string.Empty;
                    sb.Append("<td").Append(style).Append('>').Append(Inline(value)).Append("</td>");
                }
                sb.Append("</tr>");
                index++;
            }

            sb.Append("</tbody></table>\n");
            return index - 1;
        }

        /// <summary>按未转义的 | 拆分表格行</summary>
        private static List<string> SplitRow(string line)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("|", StringComparison.Ordinal))
            {
                trimmed = trimmed.Substring(1);
            }
            if (trimmed.EndsWith("|", StringComparison.Ordinal))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }

            return trimmed.Split('|').ToList();
        }

        // ---------------- 行内语法 ----------------

        private static string Inline(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            var escaped = Escape(text);

            // 行内代码先占位，避免其中的 * _ 被误处理
            var codes = new List<string>();
            escaped = Regex.Replace(escaped, "`([^`]+)`", match =>
            {
                codes.Add("<code>" + match.Groups[1].Value + "</code>");
                return "\u0001" + (codes.Count - 1) + "\u0001";
            });

            escaped = Regex.Replace(escaped, @"\*\*([^*]+)\*\*", "<strong>$1</strong>");
            escaped = Regex.Replace(escaped, @"(?<!\*)\*([^*\n]+)\*(?!\*)", "<em>$1</em>");

            // 链接
            escaped = Regex.Replace(escaped, @"\[([^\]]+)\]\(([^)\s]+)\)", match =>
            {
                var label = match.Groups[1].Value;
                var url = match.Groups[2].Value;
                return $"<a href=\"{url}\">{label}</a>";
            });

            // 还原行内代码
            escaped = Regex.Replace(escaped, "\u0001(\\d+)\u0001", match =>
            {
                var index = int.Parse(match.Groups[1].Value);
                return index >= 0 && index < codes.Count ? codes[index] : string.Empty;
            });

            return escaped;
        }

        /// <summary>去掉行内标记，用于标题与目录锚点的文本比对</summary>
        private static string StripInline(string text)
        {
            var plain = Regex.Replace(text ?? string.Empty, "`([^`]+)`", "$1");
            plain = Regex.Replace(plain, @"\*\*([^*]+)\*\*", "$1");
            plain = Regex.Replace(plain, @"\[([^\]]+)\]\([^)]+\)", "$1");
            return plain.Trim();
        }

        /// <summary>
        /// 目录里的 [文本](#1-xxx) 锚点：中文标题的 GitHub 锚点无法直接生成，
        /// 改为按链接文字匹配标题，替换成真实 id。
        /// </summary>
        private static string ResolveAnchorLinks(string html, List<Heading> headings)
        {
            return Regex.Replace(html, "<a href=\"#([^\"]*)\">([^<]+)</a>", match =>
            {
                var label = match.Groups[2].Value.Trim();
                var target = headings.FirstOrDefault(h =>
                    Normalize(h.Text) == Normalize(label)
                    || Normalize(h.Text).Contains(Normalize(label)));

                return target == null
                    ? match.Value
                    : $"<a href=\"#{target.Id}\">{match.Groups[2].Value}</a>";
            });
        }

        private static string Normalize(string text)
        {
            var sb = new StringBuilder();
            foreach (var ch in text ?? string.Empty)
            {
                if (char.IsWhiteSpace(ch) || ch == '、' || ch == '：' || ch == ':')
                {
                    continue;
                }

                sb.Append(ch);
            }

            return sb.ToString();
        }

        private static string Escape(string text)
        {
            return (text ?? string.Empty)
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;");
        }

        private const string Css = @"
* { box-sizing: border-box; }
body {
    margin: 0; padding: 24px 32px 48px 32px;
    font-family: 'Microsoft YaHei', 'Segoe UI', Arial, sans-serif;
    font-size: 15px; line-height: 1.75; color: #24292f; background: #ffffff;
}
.doc { max-width: 920px; margin: 0 auto; }
h1 { font-size: 28px; margin: 8px 0 20px 0; padding-bottom: 12px; border-bottom: 2px solid #e5e7eb; }
h2 { font-size: 22px; margin: 32px 0 14px 0; padding-bottom: 8px; border-bottom: 1px solid #eceff3; }
h3 { font-size: 18px; margin: 24px 0 10px 0; }
h4 { font-size: 16px; margin: 18px 0 8px 0; }
p { margin: 10px 0; }
a { color: #0969da; text-decoration: none; }
a:hover { text-decoration: underline; }
ul, ol { margin: 10px 0; padding-left: 28px; }
li { margin: 5px 0; }
code {
    background: #f3f4f6; border: 1px solid #e5e7eb; border-radius: 4px;
    padding: 1px 5px; font-family: Consolas, 'Courier New', monospace; font-size: 13px; color: #b31d28;
}
pre {
    background: #f6f8fa; border: 1px solid #e1e4e8; border-radius: 6px;
    padding: 12px 14px; overflow: auto; margin: 12px 0;
}
pre code { background: none; border: none; padding: 0; color: #24292f; font-size: 13px; }
table { border-collapse: collapse; width: 100%; margin: 14px 0; font-size: 14px; }
th, td { border: 1px solid #dfe2e5; padding: 8px 12px; vertical-align: top; }
th { background: #f3f4f6; font-weight: 600; text-align: left; }
tr:nth-child(even) td { background: #fafbfc; }
blockquote {
    margin: 14px 0; padding: 10px 16px; color: #57606a;
    background: #f6f8fa; border-left: 4px solid #d0d7de; border-radius: 0 4px 4px 0;
}
hr { border: none; border-top: 1px solid #e5e7eb; margin: 26px 0; }
strong { font-weight: 600; }
";
    }
}
