using System.Globalization;
using ClosedXML.Excel;

namespace Instaffo.Monitor;

public static class PoolExportWorkbook
{
    private const int MaxCellLength = 32767;

    public static void Save(string path, IReadOnlyList<PoolExportRow> vacancies)
    {
        using var workbook = new XLWorkbook();
        var all = workbook.AddWorksheet("ყველა მონაცემი");
        var compact = workbook.AddWorksheet("AI შეფასება");
        string[] allHeaders = ["Job ID", "Title", "Company", "Instaffo URL", "Location", "Work arrangement", "Languages",
            "Experience", "Skills", "Categories", "Salary", "Pool requirements", "First seen (UTC)", "Last seen (UTC)",
            "Description status", "Full description / pool snippet"];
        string[] compactHeaders = ["Job ID", "Title", "Company", "Work arrangement", "Location", "Languages",
            "Experience", "Categories", "Salary", "Skills", "Requirements", "Summary"];
        WriteRow(all, 1, allHeaders);
        WriteRow(compact, 1, compactHeaders);
        var lastColumn = allHeaders.Length;
        for (var i = 0; i < vacancies.Count; i++)
        {
            var item = vacancies[i];
            var vacancy = item.Vacancy;
            var job = vacancy.Job;
            var categories = string.Join(", ", job.SourceCategories);
            var salary = Salary(job);
            var row = i + 2;
            WriteRow(all, row, [job.Id, job.Title, job.Company, job.Url, job.Location, job.WorkArrangement, job.Languages,
                job.Experience, job.Skills, categories, salary, job.Requirements, Utc(vacancy.FirstSeen), Utc(vacancy.LastSeen),
                item.DetailStatus]);
            var description = item.Description ?? job.Description ?? "";
            var column = allHeaders.Length;
            var offset = 0;
            while (offset < description.Length)
            {
                var length = Math.Min(MaxCellLength, description.Length - offset);
                if (offset + length < description.Length && char.IsHighSurrogate(description[offset + length - 1])) length--;
                all.Cell(row, column).Value = description.Substring(offset, length);
                if (column > lastColumn)
                {
                    all.Cell(1, column).Value = $"Description continued ({column - allHeaders.Length + 1})";
                    lastColumn = column;
                }
                offset += length;
                column++;
            }
            WriteRow(compact, row, [job.Id, job.Title, job.Company, job.WorkArrangement, job.Location, job.Languages,
                job.Experience, categories, salary, Short(job.Skills, 180), Short(job.Requirements, 240), Short(job.Description, 180)]);
        }
        FormatSheet(all, vacancies.Count + 1, lastColumn);
        FormatSheet(compact, vacancies.Count + 1, compactHeaders.Length);
        all.Columns(15, lastColumn).Width = 46;
        all.Columns(16, lastColumn).Style.Alignment.WrapText = true;
        compact.Columns(10, 12).Width = 38;
        using var stream = File.Create(path);
        workbook.SaveAs(stream);
        stream.Flush(flushToDisk: true);
    }

    private static void WriteRow(IXLWorksheet sheet, int row, IReadOnlyList<string?> values)
    {
        for (var i = 0; i < values.Count; i++)
            if (values[i] is { Length: > 0 } value)
                sheet.Cell(row, i + 1).Value = Short(value, MaxCellLength);
    }

    private static void FormatSheet(IXLWorksheet sheet, int lastRow, int lastColumn)
    {
        var header = sheet.Range(1, 1, 1, lastColumn);
        header.Style.Font.Bold = true;
        header.Style.Font.FontColor = XLColor.White;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#155F51");
        sheet.Row(1).Height = 24;
        sheet.Columns(1, lastColumn).Width = 22;
        sheet.Column(1).Width = 38;
        sheet.Column(2).Width = 40;
        sheet.Column(3).Width = 32;
        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, lastRow, lastColumn).SetAutoFilter();
    }

    private static string? Salary(Job job)
    {
        if (!job.SalaryPrivate) return job.Salary;
        return string.IsNullOrWhiteSpace(job.Salary) ? "🔴 not public" : $"{job.Salary} / 🔴 not public";
    }

    private static string Utc(DateTimeOffset stamp) => stamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static string? Short(string? value, int limit) =>
        value is null ? null : DiscordEmbed.Truncate(value, limit);
}
