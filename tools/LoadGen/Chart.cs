using System.Globalization;
using System.Text;

namespace LoadGen;

/// <summary>Draws p50/p95/p99 (median of repetitions, whiskers min to max), one panel per scenario.</summary>
public static class Chart
{
    private const int Width = 960, PanelWidth = 480, PanelHeight = 270, Top = 56;

    public static string Render(Scenario[] scenarios, List<Run> runs)
    {
        var height = Top + PanelHeight * ((scenarios.Length + 1) / 2);
        var svg = new StringBuilder();
        void Add(FormattableString line) => svg.AppendLine(FormattableString.Invariant(line));
        void Text(double x, double y, string text, string fill = "#666666", string anchor = "start", int size = 12) =>
            Add($"<text x=\"{x:F1}\" y=\"{y:F1}\" fill=\"{fill}\" text-anchor=\"{anchor}\" font-size=\"{size}\">{text}</text>");

        Add($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{Width}\" height=\"{height}\" viewBox=\"0 0 {Width} {height}\" font-family=\"system-ui, Segoe UI, sans-serif\">");
        Add($"<rect width=\"{Width}\" height=\"{height}\" fill=\"#ffffff\"/>");
        Text(16, 24, "Request latency with one feature off vs on (synthetic providers)", "#191919", size: 16);
        Add($"<rect x=\"16\" y=\"36\" width=\"10\" height=\"10\" rx=\"2\" fill=\"#f47230\"/>");
        Text(32, 45, "feature off");
        Add($"<rect x=\"112\" y=\"36\" width=\"10\" height=\"10\" rx=\"2\" fill=\"#257de0\"/>");
        Text(128, 45, "feature on");
        Text(224, 45, "bars: median of repetitions; whiskers: min to max");

        for (var i = 0; i < scenarios.Length; i++)
        {
            var scenario = scenarios[i];
            double left = i % 2 * PanelWidth + 56, top = Top + i / 2 * PanelHeight + 56;
            const double plotWidth = 400, plotHeight = 170;
            var mine = runs.Where(r => r.Scenario == scenario.Key).ToList();
            var max = Math.Ceiling(mine.Max(r => r.P99Ms) * 1.1 / 100) * 100;
            double Y(double v) => top + plotHeight * (1 - v / max);

            var off = mine.Where(r => !r.Enabled).ToList();
            var on = mine.Where(r => r.Enabled).ToList();
            Text(left - 40, top - 38, scenario.Title, "#191919", size: 13);
            Text(left - 40, top - 22, FormattableString.Invariant(
                $"downstream calls per request: {Bench.Median([.. off.Select(r => r.CallsPerRequest)]):F2} off, {Bench.Median([.. on.Select(r => r.CallsPerRequest)]):F2} on"));

            for (var tick = 0; tick <= 4; tick++)
            {
                var v = max * tick / 4;
                Add($"<line x1=\"{left}\" x2=\"{left + plotWidth}\" y1=\"{Y(v):F1}\" y2=\"{Y(v):F1}\" stroke=\"{(tick == 0 ? "#c2c2c2" : "#e7e7e7")}\"/>");
                Text(left - 6, Y(v) + 4, v.ToString("F0", CultureInfo.InvariantCulture), anchor: "end", size: 11);
            }
            Text(left - 6, Y(max) - 8, "ms", anchor: "end", size: 11);

            (string Name, Func<Run, double> Value)[] groups =
                [("p50", r => r.P50Ms), ("p95", r => r.P95Ms), ("p99", r => r.P99Ms)];
            for (var g = 0; g < groups.Length; g++)
            {
                var centre = left + plotWidth * (g + 0.5) / groups.Length;
                Text(centre, top + plotHeight + 16, groups[g].Name, anchor: "middle");
                foreach (var (set, x, colour) in new[] { (off, centre - 39, "#f47230"), (on, centre + 1, "#257de0") })
                {
                    var values = set.Select(groups[g].Value).ToList();
                    var median = Bench.Median(values);
                    var y = Y(median);
                    var r = Math.Min(4, Y(0) - y);
                    Add($"<path d=\"M{x:F1} {Y(0):F1}V{y + r:F1}q0 {-r:F1} {r:F1} {-r:F1}h{38 - 2 * r:F1}q{r:F1} 0 {r:F1} {r:F1}V{Y(0):F1}z\" fill=\"{colour}\"/>");
                    Add($"<path d=\"M{x + 19:F1} {Y(values.Max()):F1}V{Y(values.Min()):F1}M{x + 14:F1} {Y(values.Max()):F1}h10M{x + 14:F1} {Y(values.Min()):F1}h10\" stroke=\"#191919\" fill=\"none\"/>");
                    Text(x + 19, Y(values.Max()) - 5, median.ToString("F0", CultureInfo.InvariantCulture), "#191919", "middle", 11);
                }
            }
        }

        svg.AppendLine("</svg>");
        return svg.ToString();
    }
}
