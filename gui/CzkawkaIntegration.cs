using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using NasTools;

namespace NasToolsGui
{
    public class CzkawkaFileItem
    {
        public string FullPath { get; set; }
        public long SizeBytes { get; set; }
        public string LastModified { get; set; }
        public string Details { get; set; }
    }

    public class CzkawkaGroup
    {
        public int GroupId { get; set; }
        public long SizeBytes { get; set; }
        public long WastedBytes { get; set; }
        public int FileCount { get; set; }
        public string Badge { get; set; }
        public string HashOrKey { get; set; }
        public List<CzkawkaFileItem> Files { get; set; }
    }

    public class CzkawkaScanResult
    {
        public string Mode { get; set; }
        public long TotalItemsFound { get; set; }
        public long TotalWastedBytes { get; set; }
        public List<CzkawkaGroup> Groups { get; set; }
    }

    public static class CzkawkaBridge
    {
        public static string FindCzkawkaCli(string nasRoot)
        {
            return FindTool(nasRoot, new[] { "windows_czkawka_cli.exe", "czkawka_cli.exe" }, "qarmin.czkawka.cli*");
        }

        public static string FindFfmpeg(string nasRoot)
        {
            return FindTool(nasRoot, new[] { "ffmpeg.exe" }, "Gyan.FFmpeg*");
        }

        private static string FindTool(string nasRoot, string[] exeNames, string wingetPkgPattern)
        {
            // 1. Check NasTools\tools\
            if (!string.IsNullOrEmpty(nasRoot))
            {
                string toolsDir = Path.Combine(nasRoot, "tools");
                for (int i = 0; i < exeNames.Length; i++)
                {
                    string p = Path.Combine(toolsDir, exeNames[i]);
                    if (File.Exists(p)) return p;
                }
            }

            // 2. Check PATH
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] pathParts = pathEnv.Split(';');
            for (int i = 0; i < pathParts.Length; i++)
            {
                string dir = pathParts[i].Trim();
                if (string.IsNullOrEmpty(dir)) continue;
                for (int j = 0; j < exeNames.Length; j++)
                {
                    string p = Path.Combine(dir, exeNames[j]);
                    if (File.Exists(p)) return p;
                }
            }

            // 3. Check WinGet Links & Packages
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string linksDir = Path.Combine(localApp, "Microsoft", "WinGet", "Links");
            for (int i = 0; i < exeNames.Length; i++)
            {
                string p = Path.Combine(linksDir, exeNames[i]);
                if (File.Exists(p)) return p;
            }

            string pkgsDir = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(pkgsDir) && !string.IsNullOrEmpty(wingetPkgPattern))
            {
                try
                {
                    string[] dirs = Directory.GetDirectories(pkgsDir, wingetPkgPattern);
                    for (int d = 0; d < dirs.Length; d++)
                    {
                        for (int i = 0; i < exeNames.Length; i++)
                        {
                            string[] found = Directory.GetFiles(dirs[d], exeNames[i], SearchOption.AllDirectories);
                            if (found.Length > 0) return found[0];
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        public static CzkawkaScanResult RunScan(
            string czkawkaExe,
            string mode,
            string[] roots,
            string[] excludeDirs,
            int maxThreads,
            int imageMaxDiff,
            int imageHashSize,
            string musicMethod,
            CancellationToken token,
            Action<ProgressInfo> progress)
        {
            if (string.IsNullOrEmpty(czkawkaExe) || !File.Exists(czkawkaExe))
                throw new FileNotFoundException("Czkawka CLI executable not found.");

            string subcmd;
            if (mode == "exact_cached") subcmd = "dup";
            else if (mode == "similar_images") subcmd = "image";
            else if (mode == "similar_music") subcmd = "music";
            else if (mode == "similar_videos") subcmd = "video";
            else if (mode == "broken_files") subcmd = "broken";
            else if (mode == "empty_folders") subcmd = "empty-folders";
            else throw new ArgumentException("Unsupported Czkawka scan mode: " + mode);

            string tempJson = Path.Combine(
                Path.GetTempPath(),
                "nastools_czk_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".json");

            try
            {
                var args = new List<string>();
                args.Add(subcmd);

                args.Add("-d");
                for (int i = 0; i < roots.Length; i++)
                {
                    args.Add(QuoteArg(roots[i]));
                }

                // Build absolute excluded directory paths across each root
                var excludedPaths = new List<string>();
                for (int r = 0; r < roots.Length; r++)
                {
                    string rootClean = roots[r].TrimEnd('\\');
                    string[] sysDirs = new[] { "$RECYCLE.BIN", "System Volume Information", ".NasMasterIndex", "Recovery" };
                    for (int s = 0; s < sysDirs.Length; s++)
                    {
                        string cand = rootClean + "\\" + sysDirs[s];
                        if (Directory.Exists(cand)) excludedPaths.Add(cand);
                    }
                    if (excludeDirs != null)
                    {
                        for (int e = 0; e < excludeDirs.Length; e++)
                        {
                            string ex = (excludeDirs[e] ?? "").Trim();
                            if (string.IsNullOrEmpty(ex)) continue;
                            if (Path.IsPathRooted(ex))
                            {
                                excludedPaths.Add(ex);
                            }
                            else
                            {
                                string cand = rootClean + "\\" + ex;
                                if (Directory.Exists(cand)) excludedPaths.Add(cand);
                            }
                        }
                    }
                }

                if (excludedPaths.Count > 0)
                {
                    args.Add("-e");
                    for (int i = 0; i < excludedPaths.Count; i++)
                    {
                        args.Add(QuoteArg(excludedPaths[i]));
                    }
                }

                if (maxThreads > 0)
                {
                    args.Add("-T");
                    args.Add(maxThreads.ToString());
                }

                if (mode == "exact_cached")
                {
                    args.Add("-t");
                    args.Add("BLAKE3");
                    args.Add("-u"); // Use prehash cache too
                }
                else if (mode == "similar_images")
                {
                    int diff = Math.Max(0, Math.Min(40, imageMaxDiff));
                    int hsz = (imageHashSize == 8 || imageHashSize == 16 || imageHashSize == 32 || imageHashSize == 64) ? imageHashSize : 16;
                    args.Add("-s");
                    args.Add(diff.ToString());
                    args.Add("-c");
                    args.Add(hsz.ToString());
                }
                else if (mode == "similar_music")
                {
                    string mm = string.Equals(musicMethod, "CONTENT", StringComparison.OrdinalIgnoreCase) ? "CONTENT" : "TAGS";
                    args.Add("-s");
                    args.Add(mm);
                }

                args.Add("-W"); // Ignore exit code 11 when matches found
                args.Add("-N"); // Do not print results to stdout
                args.Add("-C"); // Compact JSON output
                args.Add(QuoteArg(tempJson));

                if (progress != null)
                {
                    progress(new ProgressInfo
                    {
                        Stage = "Scanning with Czkawka",
                        Percent = 15,
                        Message = "Running Czkawka (" + subcmd + ") with persistent cache..."
                    });
                }

                var psi = new ProcessStartInfo
                {
                    FileName = czkawkaExe,
                    Arguments = string.Join(" ", args),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                var stderrSb = new StringBuilder();
                using (var proc = new Process())
                {
                    proc.StartInfo = psi;
                    proc.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data) && progress != null)
                        {
                            string line = e.Data.Trim();
                            if (line.Length > 120) line = line.Substring(0, 120);
                            progress(new ProgressInfo
                            {
                                Stage = "Scanning with Czkawka",
                                Percent = 45,
                                Message = line
                            });
                        }
                    };
                    proc.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (!string.IsNullOrWhiteSpace(e.Data)) stderrSb.AppendLine(e.Data);
                    };

                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    using (token.Register(delegate()
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                    }))
                    {
                        while (!proc.WaitForExit(350))
                        {
                            token.ThrowIfCancellationRequested();
                        }
                        proc.WaitForExit();
                    }

                    token.ThrowIfCancellationRequested();

                    if (proc.ExitCode != 0 && proc.ExitCode != 11)
                    {
                        string err = stderrSb.ToString().Trim();
                        throw new InvalidOperationException("Czkawka exited with code " + proc.ExitCode + (string.IsNullOrEmpty(err) ? "" : (": " + err)));
                    }
                }

                if (progress != null)
                {
                    progress(new ProgressInfo
                    {
                        Stage = "Parsing results",
                        Percent = 90,
                        Message = "Loading Czkawka JSON results..."
                    });
                }

                string rawJson = File.Exists(tempJson) ? File.ReadAllText(tempJson, Encoding.UTF8) : "[]";
                return ParseCzkawkaJson(mode, rawJson);
            }
            finally
            {
                try { if (File.Exists(tempJson)) File.Delete(tempJson); } catch { }
            }
        }

        private static string QuoteArg(string val)
        {
            if (string.IsNullOrEmpty(val)) return "\"\"";
            string clean = val.TrimEnd('\\');
            if (clean.Length == 2 && clean[1] == ':') clean += "\\";
            return "\"" + clean.Replace("\"", "\\\"") + "\"";
        }

        private static CzkawkaScanResult ParseCzkawkaJson(string mode, string rawJson)
        {
            var ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            object parsed = string.IsNullOrWhiteSpace(rawJson) ? null : ser.DeserializeObject(rawJson);

            var result = new CzkawkaScanResult
            {
                Mode = mode,
                Groups = new List<CzkawkaGroup>()
            };

            int gid = 1;
            long totalWasted = 0;
            long totalItems = 0;

            if (mode == "exact_cached")
            {
                // Map<SizeString, List<List<DupEntry>>>
                var map = parsed as Dictionary<string, object>;
                if (map != null)
                {
                    foreach (var kv in map)
                    {
                        var groupsObj = kv.Value as object[];
                        if (groupsObj == null) continue;
                        for (int g = 0; g < groupsObj.Length; g++)
                        {
                            var entries = groupsObj[g] as object[];
                            if (entries == null || entries.Length < 2) continue;
                            var grp = BuildGroupFromEntries(entries, gid++, mode);
                            result.Groups.Add(grp);
                            totalWasted += grp.WastedBytes;
                            totalItems += (grp.FileCount - 1);
                        }
                    }
                }
            }
            else if (mode == "similar_images" || mode == "similar_music" || mode == "similar_videos")
            {
                // List<List<Entry>>
                var outer = parsed as object[];
                if (outer != null)
                {
                    for (int g = 0; g < outer.Length; g++)
                    {
                        var entries = outer[g] as object[];
                        if (entries == null || entries.Length < 2) continue;
                        var grp = BuildGroupFromEntries(entries, gid++, mode);
                        result.Groups.Add(grp);
                        totalWasted += grp.WastedBytes;
                        totalItems += (grp.FileCount - 1);
                    }
                }
            }
            else if (mode == "broken_files")
            {
                // List<BrokenEntry> -> wrap each broken file as single-item group for unified UI
                var list = parsed as object[];
                if (list != null)
                {
                    for (int i = 0; i < list.Length; i++)
                    {
                        var d = list[i] as Dictionary<string, object>;
                        if (d == null) continue;
                        long sz = GetLong(d, "size");
                        string errText = ExtractBrokenError(d);
                        var files = new List<CzkawkaFileItem>
                        {
                            new CzkawkaFileItem
                            {
                                FullPath = GetStr(d, "path"),
                                SizeBytes = sz,
                                LastModified = FormatUnixSecs(GetLong(d, "modified_date")),
                                Details = errText
                            }
                        };
                        result.Groups.Add(new CzkawkaGroup
                        {
                            GroupId = gid++,
                            SizeBytes = sz,
                            WastedBytes = sz,
                            FileCount = 1,
                            Badge = "Broken File",
                            HashOrKey = errText,
                            Files = files
                        });
                        totalItems++;
                    }
                }
            }
            else if (mode == "empty_folders")
            {
                // List<string>
                var list = parsed as object[];
                if (list != null)
                {
                    for (int i = 0; i < list.Length; i++)
                    {
                        string folder = Convert.ToString(list[i]);
                        if (string.IsNullOrEmpty(folder)) continue;
                        result.Groups.Add(new CzkawkaGroup
                        {
                            GroupId = gid++,
                            SizeBytes = 0,
                            WastedBytes = 0,
                            FileCount = 1,
                            Badge = "Empty Folder",
                            HashOrKey = "0 files inside",
                            Files = new List<CzkawkaFileItem>
                            {
                                new CzkawkaFileItem
                                {
                                    FullPath = folder,
                                    SizeBytes = 0,
                                    LastModified = "",
                                    Details = "Empty directory"
                                }
                            }
                        });
                        totalItems++;
                    }
                }
            }

            result.Groups.Sort(delegate(CzkawkaGroup a, CzkawkaGroup b)
            {
                int cmp = b.WastedBytes.CompareTo(a.WastedBytes);
                if (cmp != 0) return cmp;
                return b.SizeBytes.CompareTo(a.SizeBytes);
            });
            for (int i = 0; i < result.Groups.Count; i++) result.Groups[i].GroupId = i + 1;

            result.TotalWastedBytes = totalWasted;
            result.TotalItemsFound = totalItems;
            return result;
        }

        private static CzkawkaGroup BuildGroupFromEntries(object[] entries, int gid, string mode)
        {
            var files = new List<CzkawkaFileItem>(entries.Length);
            long maxSz = 0;
            long sumSz = 0;
            string hashKey = "";

            for (int i = 0; i < entries.Length; i++)
            {
                var d = entries[i] as Dictionary<string, object>;
                if (d == null) continue;
                long sz = GetLong(d, "size");
                sumSz += sz;
                if (sz > maxSz) maxSz = sz;
                if (string.IsNullOrEmpty(hashKey)) hashKey = GetStr(d, "hash");

                string details = "";
                if (mode == "similar_images")
                {
                    long w = GetLong(d, "width");
                    long h = GetLong(d, "height");
                    long diff = GetLong(d, "difference");
                    details = string.Format("{0}x{1} • Diff {2}", w, h, diff);
                }
                else if (mode == "similar_music")
                {
                    string artist = GetStr(d, "track_artist");
                    string title = GetStr(d, "track_title");
                    long br = GetLong(d, "bitrate");
                    long len = GetLong(d, "length");
                    details = string.Format("{0} — {1} ({2} kbps, {3}s)",
                        string.IsNullOrEmpty(artist) ? "Unknown" : artist,
                        string.IsNullOrEmpty(title) ? "Untitled" : title,
                        br, len);
                }
                else if (mode == "similar_videos")
                {
                    long w = GetLong(d, "width");
                    long h = GetLong(d, "height");
                    string codec = GetStr(d, "codec");
                    details = string.Format("{0}x{1} {2}", w, h, codec);
                }

                files.Add(new CzkawkaFileItem
                {
                    FullPath = GetStr(d, "path"),
                    SizeBytes = sz,
                    LastModified = FormatUnixSecs(GetLong(d, "modified_date")),
                    Details = details
                });
            }

            // Reclaimable estimate: total bytes minus largest single copy kept
            long wasted = Math.Max(0, sumSz - maxSz);
            string badge = "Exact (BLAKE3)";
            if (mode == "similar_images") badge = "Similar Photos";
            else if (mode == "similar_music") badge = "Similar Music";
            else if (mode == "similar_videos") badge = "Similar Videos";

            return new CzkawkaGroup
            {
                GroupId = gid,
                SizeBytes = maxSz,
                WastedBytes = wasted,
                FileCount = files.Count,
                Badge = badge,
                HashOrKey = hashKey,
                Files = files
            };
        }

        private static string ExtractBrokenError(Dictionary<string, object> d)
        {
            object errsObj;
            if (!d.TryGetValue("errors", out errsObj) || errsObj == null) return "Corrupted file";
            var errs = errsObj as Dictionary<string, object>;
            if (errs == null) return "Corrupted file";
            var parts = new List<string>();
            foreach (var kv in errs)
            {
                if (kv.Value != null) parts.Add(kv.Key + ": " + Convert.ToString(kv.Value));
            }
            return parts.Count > 0 ? string.Join("; ", parts) : "Corrupted file";
        }

        private static string GetStr(Dictionary<string, object> d, string k)
        {
            object v;
            return (d != null && d.TryGetValue(k, out v) && v != null) ? Convert.ToString(v) : "";
        }

        private static long GetLong(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                long r;
                if (long.TryParse(Convert.ToString(v), out r)) return r;
            }
            return 0;
        }

        private static string FormatUnixSecs(long secs)
        {
            if (secs <= 0) return "";
            try
            {
                var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                return epoch.AddSeconds(secs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch
            {
                return "";
            }
        }
    }
}
