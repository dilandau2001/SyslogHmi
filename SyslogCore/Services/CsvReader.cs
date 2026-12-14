using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SyslogHmi.Services
{
    /// <summary>Reads CSV: quoted fields, line breaks inside them, and comma, semicolon, tab or | as separator.</summary>
    public static class CsvReader
    {
        /// <summary>Longest field accepted. A quote that is never closed would otherwise take the whole file.</summary>
        internal const int MaxField = 1024 * 1024;

        private static readonly char[] Separators = [',', ';', '\t', '|'];

        /// <summary>Opens a text file in UTF-8, UTF-16 or, if it is not valid UTF-8, in the encoding old Windows programs use.</summary>
        public static StreamReader Open(string path)
        {
            try
            {
                using var check = new StreamReader(OpenFile(path), new UTF8Encoding(false, true), true);
                var buffer = new char[64 * 1024];
                while (check.Read(buffer, 0, buffer.Length) > 0) { }
                return new StreamReader(OpenFile(path), Encoding.UTF8, true);
            }
            catch (DecoderFallbackException)
            {
                return new StreamReader(OpenFile(path), Encoding.Latin1);
            }
        }

        /// <summary>The content of the file, also if it is compressed with gzip, as the files of the old traces are.</summary>
        private static Stream OpenFile(string path)
        {
            var file = File.OpenRead(path);
            var compressed = file.ReadByte() == 0x1F && file.ReadByte() == 0x8B;
            file.Position = 0;
            return compressed ? new GZipStream(file, CompressionMode.Decompress) : file;
        }

        /// <summary>The rows of the text. Empty lines are skipped.</summary>
        public static IEnumerable<List<string>> Read(TextReader reader)
        {
            char? separator = null;
            var row = new List<string>();
            var field = new StringBuilder();
            var line = reader.ReadLine();
            while (line != null && string.IsNullOrWhiteSpace(line)) line = reader.ReadLine();

            // Excel writes this first line to say which separator it used
            if (line is { Length: 5 } && line.StartsWith("sep=", StringComparison.OrdinalIgnoreCase))
            {
                separator = line[4];
                line = reader.ReadLine();
            }

            separator ??= line == null ? ',' : Detect(line);
            var quoted = false;
            for (; line != null; line = reader.ReadLine())
            {
                if (!quoted && string.IsNullOrWhiteSpace(line)) continue;
                for (var i = 0; i < line.Length; i++)
                {
                    var c = line[i];
                    if (quoted)
                    {
                        if (c != '"') field.Append(c);
                        else if (i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                        else quoted = false;
                    }
                    else if (c == '"' && field.Length == 0) quoted = true;
                    else if (c == separator) { row.Add(field.ToString()); field.Clear(); }
                    else field.Append(c);
                }

                if (quoted)
                {
                    if (field.Length > MaxField) throw new InvalidDataException("The file has a quote that is never closed.");
                    field.Append('\n');
                    continue;
                }

                row.Add(field.ToString());
                field.Clear();
                yield return row;
                row = [];
            }

            if (!quoted) yield break;
            row.Add(field.ToString().TrimEnd('\n'));
            yield return row;
        }

        /// <summary>The separator that appears most in the headers, outside quotes.</summary>
        private static char Detect(string header)
        {
            var outside = string.Concat(header.Split('"').Where((_, i) => i % 2 == 0));
            return Separators.MaxBy(s => outside.Count(c => c == s));
        }
    }
}
