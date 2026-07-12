using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace SteamAccountSwitcher.Steam
{
    /// <summary>
    /// Minimal Valve KeyValues (VDF) text parser/serializer.
    /// Keys are matched case-insensitively; existing casing is preserved on write.
    /// </summary>
    public sealed class VdfNode
    {
        public string Key { get; set; }
        public string Value { get; set; }
        public bool IsObject => Children != null;
        public List<VdfNode> Children { get; set; }

        public static VdfNode Object(string key)
        {
            return new VdfNode { Key = key, Children = new List<VdfNode>() };
        }

        public static VdfNode ValueNode(string key, string value)
        {
            return new VdfNode { Key = key, Value = value ?? string.Empty };
        }

        public VdfNode GetChild(string key)
        {
            if (Children == null || string.IsNullOrEmpty(key))
            {
                return null;
            }

            return Children.FirstOrDefault(c =>
                string.Equals(c.Key, key, StringComparison.OrdinalIgnoreCase));
        }

        public string GetValue(string key, string defaultValue = null)
        {
            var child = GetChild(key);
            return child != null && !child.IsObject ? child.Value : defaultValue;
        }

        public void SetValue(string key, string value)
        {
            if (Children == null)
            {
                Children = new List<VdfNode>();
            }

            var existing = GetChild(key);
            if (existing != null)
            {
                if (existing.IsObject)
                {
                    existing.Children = null;
                }

                existing.Value = value ?? string.Empty;
                return;
            }

            Children.Add(ValueNode(key, value));
        }
    }

    public static class VdfKeyValues
    {
        public static VdfNode Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var tokens = Tokenize(text);
            var index = 0;
            return ParseObject(tokens, ref index, root: true);
        }

        public static VdfNode ParseFile(string path)
        {
            return Parse(File.ReadAllText(path));
        }

        public static string Serialize(VdfNode root)
        {
            var sb = new StringBuilder();
            WriteNode(sb, root, 0, isRoot: true);
            return sb.ToString();
        }

        public static void WriteFileAtomic(string path, VdfNode root)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var content = Serialize(root);
            var tempPath = path + ".tmp";
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            File.Move(tempPath, path);
        }

        private static VdfNode ParseObject(List<string> tokens, ref int index, bool root)
        {
            string key = null;
            if (!root)
            {
                if (index >= tokens.Count)
                {
                    throw new InvalidDataException("Unexpected end of VDF while reading object key.");
                }

                key = tokens[index++];
                Expect(tokens, ref index, "{");
            }
            else
            {
                // Root may start with a quoted key then {, or just an object body.
                if (index < tokens.Count && tokens[index] != "{")
                {
                    key = tokens[index++];
                    if (index < tokens.Count && tokens[index] == "{")
                    {
                        index++;
                    }
                    else
                    {
                        // Single key/value at root is unusual; treat remaining as children under key.
                        var rootNode = VdfNode.Object(key ?? "root");
                        while (index < tokens.Count)
                        {
                            rootNode.Children.Add(ParseItem(tokens, ref index));
                        }

                        return rootNode;
                    }
                }
                else if (index < tokens.Count && tokens[index] == "{")
                {
                    index++;
                    key = "root";
                }
                else
                {
                    key = "root";
                }
            }

            var node = VdfNode.Object(key ?? "root");
            while (index < tokens.Count && tokens[index] != "}")
            {
                node.Children.Add(ParseItem(tokens, ref index));
            }

            if (index < tokens.Count && tokens[index] == "}")
            {
                index++;
            }
            else if (!root)
            {
                throw new InvalidDataException("Missing closing brace in VDF object.");
            }

            // If root started with a named object, return it; otherwise if more tokens, wrap siblings.
            if (root && index < tokens.Count)
            {
                var wrapper = VdfNode.Object("root");
                wrapper.Children.Add(node);
                while (index < tokens.Count)
                {
                    wrapper.Children.Add(ParseItem(tokens, ref index));
                }

                return wrapper;
            }

            return node;
        }

        private static VdfNode ParseItem(List<string> tokens, ref int index)
        {
            if (index >= tokens.Count)
            {
                throw new InvalidDataException("Unexpected end of VDF.");
            }

            var key = tokens[index++];
            if (index >= tokens.Count)
            {
                throw new InvalidDataException($"Missing value for key '{key}'.");
            }

            if (tokens[index] == "{")
            {
                index--; // re-read key inside ParseObject
                return ParseObject(tokens, ref index, root: false);
            }

            var value = tokens[index++];
            return VdfNode.ValueNode(key, value);
        }

        private static void Expect(List<string> tokens, ref int index, string expected)
        {
            if (index >= tokens.Count || tokens[index] != expected)
            {
                throw new InvalidDataException($"Expected '{expected}' in VDF.");
            }

            index++;
        }

        private static List<string> Tokenize(string text)
        {
            var tokens = new List<string>();
            var i = 0;
            while (i < text.Length)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n')
                    {
                        i++;
                    }

                    continue;
                }

                if (c == '{' || c == '}')
                {
                    tokens.Add(c.ToString());
                    i++;
                    continue;
                }

                if (c == '"')
                {
                    i++;
                    var sb = new StringBuilder();
                    while (i < text.Length)
                    {
                        var ch = text[i++];
                        if (ch == '\\' && i < text.Length)
                        {
                            sb.Append(text[i++]);
                            continue;
                        }

                        if (ch == '"')
                        {
                            break;
                        }

                        sb.Append(ch);
                    }

                    tokens.Add(sb.ToString());
                    continue;
                }

                // Unquoted token
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] != '{' && text[i] != '}' && text[i] != '"')
                {
                    i++;
                }

                tokens.Add(text.Substring(start, i - start));
            }

            return tokens;
        }

        private static void WriteNode(StringBuilder sb, VdfNode node, int indent, bool isRoot)
        {
            if (node == null)
            {
                return;
            }

            if (node.IsObject)
            {
                if (!(isRoot && string.Equals(node.Key, "root", StringComparison.OrdinalIgnoreCase)))
                {
                    AppendIndent(sb, indent);
                    sb.Append('"').Append(Escape(node.Key)).Append('"').AppendLine();
                    AppendIndent(sb, indent);
                    sb.AppendLine("{");
                    foreach (var child in node.Children ?? Enumerable.Empty<VdfNode>())
                    {
                        WriteNode(sb, child, indent + 1, isRoot: false);
                    }

                    AppendIndent(sb, indent);
                    sb.AppendLine("}");
                }
                else
                {
                    foreach (var child in node.Children ?? Enumerable.Empty<VdfNode>())
                    {
                        WriteNode(sb, child, indent, isRoot: false);
                    }
                }
            }
            else
            {
                AppendIndent(sb, indent);
                sb.Append('"').Append(Escape(node.Key)).Append('"')
                    .Append("\t\t\"")
                    .Append(Escape(node.Value))
                    .Append('"')
                    .AppendLine();
            }
        }

        private static void AppendIndent(StringBuilder sb, int indent)
        {
            sb.Append('\t', indent);
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        public static bool TryParseBool(string value)
        {
            return value == "1" ||
                   string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        public static long TryParseLong(string value)
        {
            return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? result
                : 0;
        }
    }
}
