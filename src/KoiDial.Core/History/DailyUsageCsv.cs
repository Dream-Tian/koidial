using System.Globalization;
using System.Text;

namespace KoiDial.History;

/// <summary>
/// 用量历史 CSV 导出。表头、列顺序和数字格式与旧 <c>HistoryWindow.ExportButton_Click</c> 一致：
/// 只输出 <see cref="DailyUsageTotals.Requests"/> &gt; 0 的日 × 来源行，日期升序、同一天按
/// <see cref="DailyUsageSourceDay.SourceId"/> 序数升序；行尾是 <see cref="Environment.NewLine"/>，
/// 末尾带换行，不写 BOM。
/// </summary>
public enum CsvUsageDimension { Source, Model, Provider }

public static class DailyUsageCsv
{
    public const string Header = "date,source,output_tokens,input_tokens,requests,avg_speed_tps,cost_usd,unpriced_requests";

    public static string Build(DailyUsageReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var builder = new StringBuilder();
        builder.AppendLine(Header);

        // 不依赖（也不改）报告里的列表顺序：导出始终按日期、来源排。
        foreach (var day in report.Days.OrderBy(static day => day.Day))
        {
            foreach (var source in day.Sources.OrderBy(static source => source.SourceId, StringComparer.Ordinal))
            {
                var totals = source.Totals;
                if (totals.Requests <= 0)
                {
                    continue;
                }

                builder.Append(source.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(Escape(source.SourceId));
                builder.Append(',');
                builder.Append(totals.OutputTokens.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(totals.InputTokens.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(totals.Requests.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append((totals.AverageSpeed ?? 0).ToString("0.###", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append((totals.CostMicroUsd / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(totals.UnpricedRequests.ToString(CultureInfo.InvariantCulture));
                builder.AppendLine();
            }
        }

        return builder.ToString();
    }
    /// <summary>Export date and selected grouping; provider data is used only if explicitly recorded.</summary>
    public static string Build(IReadOnlyList<DailyUsageRow> rows, DateOnly from, DateOnly to,
        CsvUsageDimension dimension, string? sourceId = null)
    {
        if (dimension == CsvUsageDimension.Source)
            return Build(DailyUsageReports.Build(rows,from,to,sourceId));
        var builder = new StringBuilder();
        builder.AppendLine(Header.Replace(",source,", dimension == CsvUsageDimension.Model ? ",model," : ",provider,"));
        var groups = rows.Where(r => r.Requests > 0 && DailyUsageTime.TryParseDay(r.Day,out var day) &&
            day >= from && day <= to && (string.IsNullOrWhiteSpace(sourceId) || string.Equals(sourceId,"all",StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sourceId,r.SourceId,StringComparison.OrdinalIgnoreCase)))
            .GroupBy(r => (r.Day, Name: dimension == CsvUsageDimension.Model
                ? DailyUsageReports.NormalizeModelName(r.Model) : string.IsNullOrWhiteSpace(r.ProviderId) ? "未知供应商" : r.ProviderId.Trim()))
            .OrderBy(g => g.Key.Day,StringComparer.Ordinal).ThenBy(g=>g.Key.Name,StringComparer.Ordinal);
        foreach (var g in groups)
        {
            var measuredMs = g.Sum(r=>r.MeasuredMs);
            var speed = measuredMs > 0 ? g.Sum(r=>r.MeasuredOutputTokens)*1000d/measuredMs : 0;
            builder.Append(g.Key.Day).Append(',').Append(Escape(g.Key.Name)).Append(',')
                .Append(g.Sum(r=>r.OutputTokens).ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(g.Sum(r=>r.InputTokens).ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(g.Sum(r=>r.Requests).ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(speed.ToString("0.###",CultureInfo.InvariantCulture)).Append(',')
                .Append((g.Sum(r=>r.CostMicroUsd)/1_000_000m).ToString("0.######",CultureInfo.InvariantCulture)).Append(',')
                .AppendLine(g.Sum(r=>r.UnpricedRequests).ToString(CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    internal static string Escape(string text)
    {
        var first = text.TrimStart();
        if (text.Length > 0 && ((first.Length > 0 && first[0] is '=' or '+' or '-' or '@') ||
            text[0] is '\t' or '\r' or '\n')) text = "'" + text;
        return text.IndexOfAny([',','"','\r','\n']) >= 0
            ? "\"" + text.Replace("\"","\"\"") + "\"" : text;
    }
}
