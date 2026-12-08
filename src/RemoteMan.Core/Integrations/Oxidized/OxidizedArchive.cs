using System.IO.Compression;
using System.Text;

namespace RemoteMan.Core.Integrations.Oxidized;

/// <summary>What went into a config backups zip.</summary>
public sealed record OxidizedArchiveResult(int Saved, IReadOnlyList<(OxidizedNode Node, string Error)> Failed);

/// <summary>
/// "Download all" for Oxidized: the latest config of each device in one zip, one text file per device under a
/// folder per Oxidized group ("network/core-sw01.txt"). Devices Oxidized has no config for are listed in
/// MISSING.txt in the zip, so a partial download says what's missing instead of failing as a whole.
/// </summary>
public static class OxidizedArchive
{
    private static readonly HashSet<char> Bad = [.. Path.GetInvalidFileNameChars(), '/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>A safe file or folder name: characters Windows won't take become "_", and an empty name becomes "_".</summary>
    public static string SafeName(string? name)
    {
        var s = new string((name ?? "").Trim().Select(c => Bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
        return s.Length == 0 || s is "." or ".." ? "_" : s;
    }

    /// <summary>The path of each node in the zip, in the given order; a name used twice gets " (2)", " (3)"…</summary>
    public static IReadOnlyList<string> EntryNames(IReadOnlyList<OxidizedNode> nodes)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(nodes.Count);
        foreach (var n in nodes)
        {
            var folder = string.IsNullOrEmpty(n.Group) ? "" : SafeName(n.Group) + "/";
            var stem = folder + SafeName(n.Name);
            var name = stem + ".txt";
            for (var i = 2; !used.Add(name); i++) name = $"{stem} ({i}).txt";
            names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// Fetches each node's config (<paramref name="fetch"/>, a few at a time) and writes the zip to
    /// <paramref name="output"/>. <paramref name="progress"/> gets the number of devices done so far.
    /// </summary>
    public static async Task<OxidizedArchiveResult> WriteAsync(Stream output, IReadOnlyList<OxidizedNode> nodes,
        Func<OxidizedNode, CancellationToken, Task<string>> fetch, IProgress<int>? progress = null, int parallel = 4,
        CancellationToken ct = default)
    {
        var names = EntryNames(nodes);
        var texts = new string?[nodes.Count];
        var errors = new string?[nodes.Count];
        var done = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, nodes.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel), CancellationToken = ct },
            async (i, token) =>
            {
                try
                {
                    var text = await fetch(nodes[i], token);
                    if (string.IsNullOrEmpty(text)) errors[i] = "Oxidized has no config for it yet";
                    else texts[i] = text;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { errors[i] = ex.Message; }
                progress?.Report(Interlocked.Increment(ref done));
            });

        var failed = new List<(OxidizedNode, string)>();
        var saved = 0;
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                if (texts[i] is not { } text) { failed.Add((nodes[i], errors[i] ?? "no config")); continue; }
                var entry = zip.CreateEntry(names[i], CompressionLevel.Optimal);
                if (nodes[i].LastChanged is { } changed) entry.LastWriteTime = changed;
                else if (nodes[i].LastRun is { } run) entry.LastWriteTime = run;
                await using var s = entry.Open();
                await s.WriteAsync(new UTF8Encoding(false).GetBytes(text), ct);
                saved++;
            }
            if (failed.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"{failed.Count} device(s) had no config to download:").AppendLine();
                foreach (var (n, err) in failed) sb.AppendLine($"{n.FullName}{(n.Ip is { Length: > 0 } ip ? $" ({ip})" : "")}: {err}");
                var m = zip.CreateEntry("MISSING.txt");
                await using var s = m.Open();
                await s.WriteAsync(new UTF8Encoding(false).GetBytes(sb.ToString()), ct);
            }
        }
        return new OxidizedArchiveResult(saved, failed);
    }
}
