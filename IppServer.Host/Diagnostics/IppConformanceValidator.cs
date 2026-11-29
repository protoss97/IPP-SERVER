using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace IppServer.Host.Diagnostics
{
    /// <summary>
    /// IPP 响应规范一致性校验器（RFC 8011 / RFC 8010）。
    ///
    /// 目的：在"事后排查"之前就发现协议层问题。之前踩过的坑（resolution 编码错误、
    /// 缺少必选属性、非标准 printer-state-reasons、collection 多包一层）都能被这里拦住。
    ///
    /// 只做只读校验，不修改任何响应内容。
    /// </summary>
    internal static class IppConformanceValidator
    {
        internal sealed class Issue
        {
            public string Level;    // ERROR / WARN
            public string Attribute;
            public string Message;

            public override string ToString()
            {
                return $"[{Level}] {Attribute}: {Message}";
            }
        }

        private sealed class ParsedAttribute
        {
            public byte Tag;
            public string Name;
            public byte[] Value;
        }

        private static readonly HashSet<int> KnownStatusCodes = new HashSet<int>
        {
            0x0000, 0x0001, 0x0002, 0x0003, 0x0004, 0x0005, 0x0006,
            0x0400, 0x0401, 0x0402, 0x0403, 0x0404, 0x0405, 0x0406, 0x0407,
            0x0408, 0x0409, 0x040A, 0x040B, 0x040C, 0x040D, 0x040E, 0x040F,
            0x0500, 0x0501, 0x0502, 0x0503, 0x0504, 0x0505, 0x0506, 0x0507,
            0x0508, 0x0509, 0x050A, 0x050B, 0x050C, 0x050D, 0x050E, 0x050F
        };

        private static readonly HashSet<string> ValidPrinterStateReasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "none", "other", "connecting-to-device", "covered", "developer-empty", "developer-low",
            "door-open", "fuser-over-temp", "fuser-under-temp", "input-tray-missing", "interlock-open",
            "interpreter-wait", "marker-supply-empty", "marker-supply-low", "marker-waste-almost-full",
            "marker-waste-full", "media-empty", "media-jam", "media-low", "media-needed",
            "moving-to-paused", "opc-life-over", "opc-near-eol", "output-area-almost-full",
            "output-area-full", "output-tray-missing", "paused", "shutdown", "spool-area-full",
            "stopped-partly", "timed-out", "toner-empty", "toner-low", "attn-required"
        };

        private static readonly HashSet<string> ValidSides = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "one-sided", "two-sided-long-edge", "two-sided-short-edge"
        };

        private static readonly HashSet<string> ValidColorModes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "auto", "color", "monochrome", "auto-monochrome", "process-monochrome", "process-color"
        };

        private static readonly HashSet<int> ValidOperations = new HashSet<int>
        {
            0x0002, 0x0003, 0x0004, 0x0005, 0x0006, 0x0007, 0x0008, 0x0009, 0x000A, 0x000B,
            0x000C, 0x000D, 0x0010, 0x0011, 0x0012, 0x0013, 0x0016, 0x0017, 0x0018, 0x0019,
            0x001A, 0x001B, 0x001C, 0x001D, 0x001E, 0x001F, 0x0020, 0x0021, 0x0022, 0x0023,
            0x0024, 0x0025, 0x0026, 0x0027, 0x0033, 0x0034, 0x0035, 0x0036, 0x0037, 0x0038,
            0x0039, 0x003A, 0x003B, 0x003C, 0x003D, 0x003E, 0x003F, 0x0040, 0x0041, 0x0042,
            0x0043, 0x0044, 0x0045, 0x0046, 0x0047, 0x0048, 0x0049, 0x004A, 0x004B, 0x004C,
            0x004D, 0x004E, 0x004F, 0x0050, 0x0051, 0x0052, 0x0053, 0x0054, 0x0055, 0x0056,
            0x0057, 0x0058, 0x0059, 0x005A, 0x005B
        };

        /// <summary>校验一个完整的 IPP 响应报文</summary>
        internal static List<Issue> Validate(byte[] payload, bool printerAttributesResponse = true)
        {
            var issues = new List<Issue>();

            if (payload == null || payload.Length < 8)
            {
                Add(issues, "ERROR", "报文", "长度不足 8 字节");
                return issues;
            }

            var version = ReadU16(payload, 0);
            var statusCode = ReadU16(payload, 2);

            if (version != 0x0101 && version != 0x0200)
            {
                Add(issues, "ERROR", "version-number", $"非法的 IPP 版本 0x{version:X4}（应为 0x0101 或 0x0200）");
            }

            if (!KnownStatusCodes.Contains(statusCode))
            {
                Add(issues, "ERROR", "status-code", $"未知的状态码 0x{statusCode:X4}");
            }

            var attributes = new List<ParsedAttribute>();
            var collectionDepth = 0;
            var cursor = 8;
            var endOfAttributes = false;

            while (cursor < payload.Length)
            {
                var tag = payload[cursor++];

                if (tag == 0x03)
                {
                    endOfAttributes = true;
                    break;
                }

                // 分隔符/分组标记
                if (tag < 0x10)
                {
                    continue;
                }

                if (cursor + 2 > payload.Length)
                {
                    Add(issues, "ERROR", "报文", "属性名字段被截断");
                    return issues;
                }

                var nameLength = ReadU16(payload, cursor);
                cursor += 2;

                if (cursor + nameLength > payload.Length)
                {
                    Add(issues, "ERROR", "报文", "属性名长度越界");
                    return issues;
                }

                var name = nameLength > 0 ? Encoding.ASCII.GetString(payload, cursor, nameLength) : string.Empty;
                cursor += nameLength;

                if (cursor + 2 > payload.Length)
                {
                    Add(issues, "ERROR", "报文", "属性值长度字段被截断");
                    return issues;
                }

                var valueLength = ReadU16(payload, cursor);
                cursor += 2;

                if (cursor + valueLength > payload.Length)
                {
                    Add(issues, "ERROR", string.IsNullOrEmpty(name) ? "报文" : name, "属性值长度越界");
                    return issues;
                }

                var value = new byte[valueLength];
                if (valueLength > 0)
                {
                    Buffer.BlockCopy(payload, cursor, value, 0, valueLength);
                }

                cursor += valueLength;

                if (tag == 0x34)
                {
                    collectionDepth++;
                }
                else if (tag == 0x37)
                {
                    collectionDepth--;
                    if (collectionDepth < 0)
                    {
                        Add(issues, "ERROR", name, "endCollection 数量多于 begCollection");
                        collectionDepth = 0;
                    }
                }

                ValidateValueShape(issues, tag, name, value);

                if (!string.IsNullOrEmpty(name))
                {
                    attributes.Add(new ParsedAttribute { Tag = tag, Name = name, Value = value });
                }
            }

            if (!endOfAttributes)
            {
                Add(issues, "ERROR", "报文", "缺少 end-of-attributes-tag (0x03)");
            }

            if (collectionDepth != 0)
            {
                Add(issues, "ERROR", "报文", $"collection 未闭合（深度 {collectionDepth}）");
            }

            // 顺序：attributes-charset 必须在最前，其次是 attributes-natural-language
            if (attributes.Count < 2)
            {
                Add(issues, "ERROR", "报文", "缺少 attributes-charset / attributes-natural-language");
            }
            else
            {
                if (attributes[0].Name != "attributes-charset" || attributes[0].Tag != 0x47)
                {
                    Add(issues, "ERROR", "attributes-charset", "必须是第一个属性且 tag=0x47");
                }

                if (attributes[1].Name != "attributes-natural-language" || attributes[1].Tag != 0x48)
                {
                    Add(issues, "ERROR", "attributes-natural-language", "必须是第二个属性且 tag=0x48");
                }
            }

            ValidateSemantics(issues, attributes, printerAttributesResponse);
            return issues;
        }

        /// <summary>校验 tag 与值长度是否匹配（RFC 8010 第 3.5 节）</summary>
        private static void ValidateValueShape(List<Issue> issues, byte tag, string name, byte[] value)
        {
            var length = value?.Length ?? 0;

            switch (tag)
            {
                case 0x21: // integer
                    if (length != 4) Add(issues, "ERROR", name, $"integer 值长度应为 4，实际 {length}");
                    break;
                case 0x22: // boolean
                    if (length != 1) Add(issues, "ERROR", name, $"boolean 值长度应为 1，实际 {length}");
                    else if (value[0] != 0 && value[0] != 1) Add(issues, "ERROR", name, $"boolean 值非法：0x{value[0]:X2}");
                    break;
                case 0x23: // enum
                    if (length != 4) Add(issues, "ERROR", name, $"enum 值长度应为 4，实际 {length}");
                    break;
                case 0x31: // dateTime
                    if (length != 11) Add(issues, "ERROR", name, $"dateTime 值长度应为 11，实际 {length}");
                    else
                    {
                        var sign = value[8];
                        if (sign != (byte)'+' && sign != (byte)'-')
                        {
                            Add(issues, "ERROR", name, $"dateTime 时区符号必须是 ASCII '+' 或 '-'，实际 0x{sign:X2}");
                        }

                        var month = value[2];
                        if (month < 1 || month > 12) Add(issues, "ERROR", name, $"dateTime 月份非法：{month}");
                        var day = value[3];
                        if (day < 1 || day > 31) Add(issues, "ERROR", name, $"dateTime 日期非法：{day}");
                    }
                    break;
                case 0x32: // resolution
                    if (length != 9) Add(issues, "ERROR", name, $"resolution 值长度应为 9，实际 {length}");
                    break;
                case 0x33: // rangeOfInteger
                    if (length != 8) Add(issues, "ERROR", name, $"rangeOfInteger 值长度应为 8，实际 {length}");
                    break;
                case 0x34: // begCollection
                    if (length != 0) Add(issues, "ERROR", name, $"begCollection 值长度应为 0，实际 {length}");
                    break;
                case 0x37: // endCollection
                    if (length != 0) Add(issues, "ERROR", name, $"endCollection 值长度应为 0，实际 {length}");
                    break;
                case 0x4A: // memberAttrName
                    if (length == 0) Add(issues, "ERROR", name, "memberAttrName 的值为空");
                    break;
            }
        }

        /// <summary>按属性名做语义校验</summary>
        private static void ValidateSemantics(List<Issue> issues, List<ParsedAttribute> attributes, bool printerAttributesResponse)
        {
            string TextOf(ParsedAttribute a) => a.Value == null ? string.Empty : Encoding.UTF8.GetString(a.Value).TrimEnd('\0');
            int IntOf(ParsedAttribute a) => a.Value != null && a.Value.Length == 4
                ? (a.Value[0] << 24) | (a.Value[1] << 16) | (a.Value[2] << 8) | a.Value[3]
                : -1;

            var groups = attributes.GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            // ---- printer-state / reasons ----
            if (groups.TryGetValue("printer-state", out var states))
            {
                var state = IntOf(states[0]);
                if (state != 3 && state != 4 && state != 5)
                {
                    Add(issues, "ERROR", "printer-state", $"取值必须是 3(idle)/4(processing)/5(stopped)，实际 {state}");
                }
            }

            if (groups.TryGetValue("printer-state-reasons", out var reasons))
            {
                var values = reasons.Select(TextOf).ToList();
                foreach (var reason in values)
                {
                    if (!ValidPrinterStateReasons.Contains(reason))
                    {
                        Add(issues, "WARN", "printer-state-reasons", $"非标准取值 '{reason}'（客户端可能误判为异常）");
                    }
                }

                if (values.Count > 1 && values.Any(v => string.Equals(v, "none", StringComparison.OrdinalIgnoreCase)))
                {
                    Add(issues, "ERROR", "printer-state-reasons", "none 必须单独出现，不能与其他原因并列");
                }
            }

            // ---- sides-supported ----
            if (groups.TryGetValue("sides-supported", out var sides))
            {
                foreach (var side in sides.Select(TextOf))
                {
                    if (!ValidSides.Contains(side))
                    {
                        Add(issues, "ERROR", "sides-supported", $"非法取值 '{side}'");
                    }
                }
            }

            // ---- print-color-mode-supported ----
            if (groups.TryGetValue("print-color-mode-supported", out var colorModes))
            {
                foreach (var mode in colorModes.Select(TextOf))
                {
                    if (!ValidColorModes.Contains(mode))
                    {
                        Add(issues, "ERROR", "print-color-mode-supported", $"非法取值 '{mode}'");
                    }
                }
            }

            // ---- print-quality-supported ----
            if (groups.TryGetValue("print-quality-supported", out var qualities))
            {
                foreach (var quality in qualities)
                {
                    var value = IntOf(quality);
                    if (value != 3 && value != 4 && value != 5)
                    {
                        Add(issues, "ERROR", "print-quality-supported", $"非法取值 {value}（应为 3/4/5）");
                    }
                }
            }

            // ---- operations-supported ----
            if (groups.TryGetValue("operations-supported", out var operations))
            {
                foreach (var operation in operations)
                {
                    var value = IntOf(operation);
                    if (!ValidOperations.Contains(value))
                    {
                        Add(issues, "WARN", "operations-supported", $"未知操作码 0x{value:X4}");
                    }
                }
            }

            // ---- job-state / job-state-reasons ----
            if (groups.TryGetValue("job-state", out var jobStates))
            {
                var state = IntOf(jobStates[0]);
                if (state < 3 || state > 9)
                {
                    Add(issues, "ERROR", "job-state", $"取值必须在 3-9 之间，实际 {state}");
                }
            }

            // ---- 必选属性（RFC 8011 第 5.4 节）----
            var mandatory = new[]
            {
                "printer-uri-supported", "uri-authentication-supported", "uri-security-supported",
                "printer-name", "printer-state", "printer-state-reasons", "printer-is-accepting-jobs",
                "ipp-versions-supported", "operations-supported", "charset-configured",
                "charset-supported", "natural-language-configured", "generated-natural-language-supported"
            };

            foreach (var name in printerAttributesResponse ? mandatory : new string[0])
            {
                if (!groups.ContainsKey(name))
                {
                    Add(issues, "WARN", name, "缺少 RFC 8011 规定的必选属性（driverless 等严格客户端可能拒绝）");
                }
            }

            // ---- URI 格式 ----
            if (groups.TryGetValue("printer-uri-supported", out var uris))
            {
                foreach (var uri in uris.Select(TextOf))
                {
                    if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
                    {
                        Add(issues, "ERROR", "printer-uri-supported", $"不是合法 URI：'{uri}'");
                    }
                    else if (parsed.Scheme != "ipp" && parsed.Scheme != "ipps"
                             && parsed.Scheme != "http" && parsed.Scheme != "https")
                    {
                        Add(issues, "ERROR", "printer-uri-supported", $"URI scheme 非法：'{parsed.Scheme}'");
                    }
                }
            }

            // ---- 文本类属性必须是 textWithoutLanguage (0x41) ----
            foreach (var name in new[] { "printer-info", "printer-location", "printer-make-and-model", "printer-device-id" })
            {
                if (groups.TryGetValue(name, out var list) && list[0].Tag != 0x41)
                {
                    Add(issues, "ERROR", name, $"应为 textWithoutLanguage(0x41)，实际 0x{list[0].Tag:X2}");
                }
            }

            // ---- printer-name 必须是 nameWithoutLanguage (0x42) ----
            if (groups.TryGetValue("printer-name", out var names) && names[0].Tag != 0x42)
            {
                Add(issues, "ERROR", "printer-name", $"应为 nameWithoutLanguage(0x42)，实际 0x{names[0].Tag:X2}");
            }
        }

        private static void Add(List<Issue> issues, string level, string attribute, string message)
        {
            issues.Add(new Issue { Level = level, Attribute = attribute, Message = message });
        }

        private static int ReadU16(byte[] buffer, int offset)
        {
            return (buffer[offset] << 8) | buffer[offset + 1];
        }
    }
}
