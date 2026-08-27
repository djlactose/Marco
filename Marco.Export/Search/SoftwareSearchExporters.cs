using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Marco.Export.Search;

/// <summary>Writes a <see cref="SoftwareSearchResult"/> as JSON (query, counts and hits) or CSV (one flat row per
/// hit) — same encoding conventions as the scan exporters, and the same column order as the <c>software.csv</c>
/// companion file with the source scan prepended, so a search export drops into the same spreadsheet.</summary>
public static class SoftwareSearchExporters
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void ExportJson(SoftwareSearchResult result, string path)
        => File.WriteAllText(path, JsonSerializer.Serialize(result, JsonOptions), new UTF8Encoding(false));

    public static void ExportCsv(SoftwareSearchResult result, string path)
    {
        var sb = new StringBuilder();
        Row(sb, "ScanLabel", "ScanTimestamp", "MachineAddress", "MachineName", "OperatingSystem",
            "DisplayName", "Version", "Publisher", "InstallDate", "Source");
        foreach (var hit in result.Hits)
            Row(sb, hit.ScanLabel, hit.ScanTimestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                hit.MachineAddress, hit.MachineName, hit.OsCaption,
                hit.DisplayName, hit.Version, hit.Publisher,
                hit.InstallDate?.ToString("yyyy-MM-dd") ?? "", hit.Source.ToString());

        // BOM so Excel opens it as UTF-8, matching CsvExporter.
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static void Row(StringBuilder sb, params string?[] cells)
    {
        for (int i = 0; i < cells.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(Escape(cells[i]));
        }
        sb.Append("\r\n");
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        bool needsQuote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        return needsQuote ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}
