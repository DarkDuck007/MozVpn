using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace DirtySocksASP
{
   /// <summary>
   /// Client telemetry submitted under /report/{category}. Each category is a persisted value -> count table.
   /// The wire format (form field per category, "Success" reply, key,count CSV files and /getreport output)
   /// is unchanged so existing clients and scripts keep working.
   /// </summary>
   public static class ReportStore
   {
      public sealed class Category
      {
         public required string Name { get; init; }
         public required string Title { get; init; }
         public required string Field { get; init; }
         public required string FilePath { get; init; }
         public ConcurrentDictionary<string, int> Counts { get; } = new();
         public object FileLock { get; } = new();
         public long LastReportTicks;
         public long ReportsSinceStart;
         public long Total => Counts.Values.Sum(v => (long)v);
      }

      // A client can send any string; cap what we keep so a misbehaving client cannot grow memory or the CSVs.
      const int MaxValueLength = 200;
      const int MaxDistinctValues = 2000;
      const string OverflowKey = "(other)";

      static readonly List<Category> _categories = new();

      static ReportStore()
      {
         Register("stunsuccess", "Successful STUN servers", "stun", "stun_success_stats.csv");
         Register("nattypes", "Client NAT types", "nat", "nat_type_stats.csv");
      }

      public static IReadOnlyList<Category> Categories => _categories;

      static void Register(string name, string title, string field, string filePath)
      {
         var category = new Category { Name = name, Title = title, Field = field, FilePath = filePath };
         Load(category);
         _categories.Add(category);
      }

      public static Category? Find(string name) =>
         _categories.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

      public static void Record(Category category, string rawValue)
      {
         string value = Sanitize(rawValue);
         if (!category.Counts.ContainsKey(value) && category.Counts.Count >= MaxDistinctValues)
            value = OverflowKey;
         category.Counts.AddOrUpdate(value, 1, (_, count) => count == int.MaxValue ? count : count + 1);
         Interlocked.Increment(ref category.ReportsSinceStart);
         Interlocked.Exchange(ref category.LastReportTicks, DateTime.UtcNow.Ticks);
         Save(category);
      }

      static string Sanitize(string value)
      {
         var sb = new StringBuilder(Math.Min(value.Length, MaxValueLength));
         foreach (char c in value.Trim())
         {
            if (sb.Length >= MaxValueLength)
               break;
            // ',' and newlines would corrupt the key,count CSV.
            sb.Append(char.IsControl(c) || c == ',' ? ' ' : c);
         }
         string result = sb.ToString().Trim();
         return result.Length == 0 ? "(empty)" : result;
      }

      static void Load(Category category)
      {
         try
         {
            if (!File.Exists(category.FilePath))
               return;
            foreach (string line in File.ReadAllLines(category.FilePath))
            {
               int comma = line.LastIndexOf(',');
               if (comma > 0 && int.TryParse(line.AsSpan(comma + 1), out int count))
                  category.Counts[line[..comma]] = count;
            }
         }
         catch (Exception ex)
         {
            Console.WriteLine($"Error reading {category.FilePath}: {ex.Message}");
         }
      }

      static void Save(Category category)
      {
         lock (category.FileLock)
         {
            try
            {
               // Write then rename, so a crash or full disk cannot leave a truncated stats file behind.
               string tmp = category.FilePath + ".tmp";
               File.WriteAllLines(tmp, category.Counts.Select(kvp => $"{kvp.Key},{kvp.Value}"));
               File.Move(tmp, category.FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
               Console.WriteLine($"Error writing {category.FilePath}: {ex.Message}");
            }
         }
      }

      public static string ToCsv(Category category) =>
         string.Join("\n", category.Counts.Select(kvp => $"{kvp.Key},{kvp.Value}"));

      public static string ServerVersion
      {
         get
         {
            Assembly asm = typeof(ReportStore).Assembly;
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            string built = File.Exists(asm.Location)
               ? File.GetLastWriteTimeUtc(asm.Location).ToString("yyyy-MM-dd HH:mm 'UTC'")
               : "unknown";
            return $"{info ?? asm.GetName().Version?.ToString() ?? "?"} (built {built}, protocol " +
                   $"v{MozUtil.Types.MozProtocol.CurrentVersion}, min v{MozUtil.Types.MozProtocol.MinimumVersion})";
         }
      }

      public static string ToJson(IEnumerable<Category> categories)
      {
         var payload = new Dictionary<string, object>
         {
            ["server"] = ServerSnapshot(),
            ["reports"] = categories.ToDictionary(c => c.Name, c => (object)new Dictionary<string, object>
            {
               ["title"] = c.Title,
               ["total"] = c.Total,
               ["reportsSinceStart"] = Interlocked.Read(ref c.ReportsSinceStart),
               ["values"] = c.Counts.OrderByDescending(kvp => kvp.Value).ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
            }),
         };
         return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
      }

      static Dictionary<string, object> ServerSnapshot()
      {
         TimeSpan uptime = DateTime.UtcNow - StaticData.ServerStartDateTime;
         return new Dictionary<string, object>
         {
            ["alias"] = Alias ?? "",
            ["version"] = ServerVersion,
            ["uptimeSeconds"] = (long)uptime.TotalSeconds,
            ["lnServers"] = ClientManager.ReliableClients.Count,
            ["lnServersReaped"] = ClientManager.TotalReaped,
            ["activeConnections"] = StaticData.TotalActiveConnections,
            ["threads"] = Process.GetCurrentProcess().Threads.Count,
         };
      }

      static string? Alias => Environment.GetEnvironmentVariable("MOZ_SERVER_ALIAS")
                              ?? Environment.GetEnvironmentVariable("SERVER_ALIAS");

      public static string ToHtml(IReadOnlyList<Category> categories)
      {
         static string E(string s) => WebUtility.HtmlEncode(s);
         TimeSpan up = DateTime.UtcNow - StaticData.ServerStartDateTime;
         string title = Alias is { Length: > 0 } a ? $"Moz reports · {a}" : "Moz reports";

         var sb = new StringBuilder();
         sb.Append("""
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
""");
         sb.Append($"<title>{E(title)}</title>");
         sb.Append("""
<style>
:root{color-scheme:light dark;--fg:#1d1d1f;--muted:#6e6e73;--bg:#fafafa;--card:#fff;--line:#e5e5ea;--bar:#3b82f6}
@media(prefers-color-scheme:dark){:root{--fg:#f2f2f7;--muted:#98989f;--bg:#111113;--card:#1c1c1f;--line:#2c2c30;--bar:#60a5fa}}
body{margin:0;font:14px/1.45 system-ui,sans-serif;color:var(--fg);background:var(--bg)}
main{max-width:960px;margin:0 auto;padding:24px 16px 48px}
h1{font-size:22px;margin:0 0 4px}h2{font-size:16px;margin:0}
.sub{color:var(--muted);margin:0 0 20px}
.stats{display:flex;flex-wrap:wrap;gap:8px;margin-bottom:24px}
.stat{background:var(--card);border:1px solid var(--line);border-radius:8px;padding:8px 12px;min-width:110px}
.stat b{display:block;font-size:18px;font-variant-numeric:tabular-nums}.stat span{color:var(--muted);font-size:12px}
section{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:16px;margin-bottom:16px}
.head{display:flex;justify-content:space-between;align-items:baseline;gap:12px;margin-bottom:10px;flex-wrap:wrap}
.head small{color:var(--muted)}.head a{color:var(--muted);margin-left:10px}
table{width:100%;border-collapse:collapse}td{padding:5px 6px;border-top:1px solid var(--line);vertical-align:middle}
td.k{word-break:break-all}td.n{text-align:right;font-variant-numeric:tabular-nums;white-space:nowrap;width:1%}
td.b{width:35%}.bar{height:8px;border-radius:4px;background:var(--bar);min-width:2px}
.empty{color:var(--muted)}
</style></head><body><main>
""");
         sb.Append($"<h1>{E(title)}</h1><p class=\"sub\">{E(ServerVersion)} · up {(int)up.TotalDays}d {up.Hours}h {up.Minutes}m · " +
                   $"generated {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC</p>");

         sb.Append("<div class=\"stats\">");
         void Stat(string label, string value) => sb.Append($"<div class=\"stat\"><b>{E(value)}</b><span>{E(label)}</span></div>");
         Stat("LN servers", ClientManager.ReliableClients.Count.ToString());
         Stat("Active streams", StaticData.TotalActiveConnections.ToString());
         Stat("Threads", Process.GetCurrentProcess().Threads.Count.ToString());
         Stat("Reaped LN servers", ClientManager.TotalReaped.ToString());
         foreach (Category c in categories)
            Stat(c.Title, c.Total.ToString("N0"));
         sb.Append("</div>");

         foreach (Category c in categories)
         {
            var rows = c.Counts.OrderByDescending(kvp => kvp.Value).ThenBy(kvp => kvp.Key).ToArray();
            long total = Math.Max(1, c.Total);
            int max = rows.Length == 0 ? 1 : Math.Max(1, rows[0].Value);
            long last = Interlocked.Read(ref c.LastReportTicks);
            string lastText = last == 0 ? "none since start" : $"last {new DateTime(last, DateTimeKind.Utc):yyyy-MM-dd HH:mm} UTC";

            sb.Append($"<section id=\"{E(c.Name)}\"><div class=\"head\"><h2>{E(c.Title)}</h2><small>" +
                      $"{c.Total:N0} reports · {rows.Length} distinct · {Interlocked.Read(ref c.ReportsSinceStart):N0} since start, {lastText}" +
                      $"<a href=\"/report/{E(c.Name)}\">view</a><a href=\"/getreport/{E(c.Name)}\">csv</a></small></div>");
            if (rows.Length == 0)
            {
               sb.Append("<p class=\"empty\">No reports yet.</p></section>");
               continue;
            }
            sb.Append("<table>");
            foreach (var row in rows)
            {
               double pct = 100.0 * row.Value / total;
               double width = 100.0 * row.Value / max;
               sb.Append($"<tr><td class=\"k\">{E(row.Key)}</td><td class=\"b\"><div class=\"bar\" style=\"width:{width:0.#}%\"></div></td>" +
                         $"<td class=\"n\">{row.Value:N0}</td><td class=\"n\">{pct:0.0}%</td></tr>");
            }
            sb.Append("</table></section>");
         }
         sb.Append("<p class=\"sub\"><a href=\"/report?format=json\">JSON</a></p></main></body></html>");
         return sb.ToString();
      }
   }
}
