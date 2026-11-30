using System.Linq;
using System.Text;
using DataManager;
using UnityEngine;

// A pick handler that reports every array's value at the point picked and
// toggles the highlight on what was picked. It names no renderer: it works
// the same in the PVLink and ABR examples (SPEC.md 17.6).
public class ReportValues : DMPickHandler
{
    /// <summary>The last report, one line, for a status display.</summary>
    public string Last { get; private set; } = "";

    public override async void OnPick(DMPick pick)
    {
        var a = pick.Address;
        bool on = !pick.Source.IsHighlighted(a);
        pick.Source.SetHighlight(a, on);

        var info = await pick.Client.GetInfoAsync(a.Key, a.Time, a.Hash);
        if (!info.IsOK)
        {
            Last = $"{Name(a.Key)}: {info.Status}";
            return;
        }

        // A surface hit blends the triangle's three points; anything else is one point.
        bool blend = a.Kind == DMPickKind.Cell && a.Points != null && a.Weights != null;
        int[] points = blend ? a.Points : new[] { a.Point };
        float[] weights = blend ? a.Weights : new[] { 1f };
        var values = await pick.Client.GetValuesAsync(a, info.ArrayNames, points);
        if (!values.IsOK)
        {
            Last = $"{Name(a.Key)}: {values.Status}";
            return;
        }

        var report = new StringBuilder($"[Pick] {a}{(on ? "" : " (highlight off)")}\n");
        string brief = "";
        foreach (var arr in values.Arrays)
        {
            var v = new float[arr.Components];
            for (int i = 0; i < points.Length; i++)
                for (int c = 0; c < arr.Components; c++)
                    v[c] += weights[i] * arr[i, c];
            string text = string.Join(", ", v.Select(x => x.ToString("G4")));
            report.AppendLine($"  {arr.Name} = {text}");
            if (brief.Length < 80) brief += $", {arr.Name} {(arr.Components == 1 ? text : $"({text})")}";
        }
        Last = $"{Name(a.Key)} {a.Kind.ToString().ToLower()} {(a.Kind == DMPickKind.Point ? a.Point : a.Cell)}{brief}";
        Debug.Log(report.ToString());
    }

    private static string Name(string key) => key.Substring(key.LastIndexOf('/') + 1);
}
