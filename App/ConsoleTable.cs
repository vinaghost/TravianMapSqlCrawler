using System.Text;

namespace App
{
    internal static class ConsoleTable
    {
        public static void Write(string[] headers, IEnumerable<string[]> rows, params int[] rightAlignedColumns)
        {
            var body = rows.ToList();
            var widths = headers.Select((header, i) => body.Select(row => row[i].Length).Append(header.Length).Max()).ToArray();

            var sb = new StringBuilder();
            AppendRow(sb, headers);
            sb.AppendLine(new string('-', widths.Sum() + (2 * (widths.Length - 1))));
            foreach (var row in body)
            {
                AppendRow(sb, row);
            }

            Console.Out.Write(sb.ToString());

            void AppendRow(StringBuilder builder, string[] cells)
            {
                var line = string.Join("  ", cells.Select((cell, i) => rightAlignedColumns.Contains(i) ? cell.PadLeft(widths[i]) : cell.PadRight(widths[i])));
                builder.AppendLine(line.TrimEnd());
            }
        }
    }
}