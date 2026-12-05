using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NasTools
{
    public class ProgressInfo
    {
        public string Stage { get; set; }
        public double Percent { get; set; }
        public long ProcessedItems { get; set; }
        public long TotalItems { get; set; }
        public long ProcessedBytes { get; set; }
        public long TotalBytes { get; set; }
        public string CurrentPath { get; set; }
        public string Message { get; set; }
    }

    public class IndexEntry
    {
        public string RelativePath { get; set; }
        public long Size { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public string Sha256 { get; set; }
    }

    public class ScannedFile
    {
        public string FullPath { get; set; }
        public string RelativePath { get; set; }
        public long Size { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public string QuickHash { get; set; }
        public string Sha256 { get; set; }
    }

    public class DuplicateGroup
    {
        public int GroupId { get; set; }
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; }
        public int FileCount { get; set; }
        public long WastedBytes { get; set; }
        public List<ScannedFile> Files { get; set; }
    }

    public class DuplicateScanResult
    {
        public long TotalFilesScanned { get; set; }
        public long TotalBytesScanned { get; set; }
        public long EmptyFilesSkipped { get; set; }
        public long AccessErrors { get; set; }
        public List<string> ErrorMessages { get; set; }
        public List<DuplicateGroup> Groups { get; set; }
        public long TotalDuplicateFiles { get; set; }
        public long TotalWastedBytes { get; set; }
    }

    public class IncomingCheckItem
    {
        public string SourceFullPath { get; set; }
        public string SourceRelativePath { get; set; }
        public long Size { get; set; }
        public long LastWriteUtcTicks { get; set; }
        public string Sha256 { get; set; }
        public string Status { get; set; } // "New", "DuplicateOnDestination", "DuplicateInBatch", "NeedsTargetCheck", "InUse", "Error"
        public string ExistingMatchPath { get; set; }
        public string ErrorMessage { get; set; }
    }

    public class IndexUpdateResult
    {
        public int TotalFiles { get; set; }
        public int ReusedFromIndex { get; set; }
        public int NewlyHashed { get; set; }
        public int RemovedMissing { get; set; }
        public int Errors { get; set; }
        public long TotalBytes { get; set; }
    }

    public static class FastEngine
    {
        private static readonly HashSet<string> DefaultExcludedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$RECYCLE.BIN",
            "System Volume Information",
            "$WinREAgent",
            "Recovery",
            "Config.Msi",
            "MSOCache",
            ".NasMasterIndex"
        };

        public static bool IsFileLockedOrInUse(string filePath)
        {
            try
            {
                // Opening with FileShare.Read succeeds if only readers exist,
                // and throws IOException if another process (e.g., SMB upload) has write access open.
                using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    return false;
                }
            }
            catch (IOException)
            {
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }
        }

        public static string ComputeSha256(string filePath)
        {
            return ComputeSha256(filePath, CancellationToken.None);
        }

        public static string ComputeSha256(string filePath, CancellationToken token)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1048576, FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[1048576];
                int bytesRead;
                while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, bytesRead, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return BytesToHex(sha.Hash);
            }
        }

        public static string ComputeQuickHash(string filePath, long size)
        {
            const int sampleSize = 65536; // 64 KB head + 64 KB tail
            if (size <= sampleSize * 2)
            {
                return ComputeSha256(filePath);
            }

            using (var sha = SHA256.Create())
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, sampleSize))
            {
                byte[] buffer = new byte[sampleSize];
                int readHead = stream.Read(buffer, 0, sampleSize);
                sha.TransformBlock(buffer, 0, readHead, null, 0);

                stream.Seek(-sampleSize, SeekOrigin.End);
                int readTail = stream.Read(buffer, 0, sampleSize);
                sha.TransformFinalBlock(buffer, 0, readTail);

                return BytesToHex(sha.Hash);
            }
        }

        private static string BytesToHex(byte[] bytes)
        {
            char[] c = new char[bytes.Length * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < bytes.Length; i++)
            {
                c[i * 2] = hex[bytes[i] >> 4];
                c[i * 2 + 1] = hex[bytes[i] & 0xF];
            }
            return new string(c);
        }

        private static void ReportProgress(Action<ProgressInfo> progress, ProgressInfo info)
        {
            if (progress != null)
            {
                try { progress(info); } catch { }
            }
        }

        public static List<ScannedFile> WalkFiles(
            IEnumerable<string> roots,
            string[] extraExcludedDirs,
            string[] excludedFileNames,
            out long accessErrors,
            out List<string> errorMessages)
        {
            return WalkFiles(
                roots,
                extraExcludedDirs,
                excludedFileNames,
                out accessErrors,
                out errorMessages,
                CancellationToken.None,
                null);
        }

        public static List<ScannedFile> WalkFiles(
            IEnumerable<string> roots,
            string[] extraExcludedDirs,
            string[] excludedFileNames,
            out long accessErrors,
            out List<string> errorMessages,
            CancellationToken token,
            Action<ProgressInfo> progress)
        {
            var excludedDirs = new HashSet<string>(DefaultExcludedDirs, StringComparer.OrdinalIgnoreCase);
            if (extraExcludedDirs != null)
            {
                foreach (var d in extraExcludedDirs)
                {
                    if (!string.IsNullOrWhiteSpace(d)) excludedDirs.Add(d.Trim());
                }
            }

            var excludedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (excludedFileNames != null)
            {
                foreach (var f in excludedFileNames)
                {
                    if (!string.IsNullOrWhiteSpace(f)) excludedFiles.Add(f.Trim());
                }
            }

            var results = new List<ScannedFile>();
            var errors = new List<string>();
            long errCount = 0;
            long totalBytes = 0;
            long lastReportTick = Environment.TickCount;

            foreach (var rawRoot in roots)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawRoot)) continue;
                string root = Path.GetFullPath(rawRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (root.Length == 2 && root[1] == ':') root += Path.DirectorySeparatorChar;

                if (!Directory.Exists(root))
                {
                    errCount++;
                    errors.Add("Root path not found: " + root);
                    continue;
                }

                string baseForRel = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var stack = new Stack<string>();
                stack.Push(root);

                while (stack.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    string currentDir = stack.Pop();
                    IEnumerable<string> subDirs;
                    try
                    {
                        subDirs = Directory.EnumerateDirectories(currentDir);
                    }
                    catch (Exception ex)
                    {
                        errCount++;
                        if (errors.Count < 200) errors.Add(currentDir + " -> " + ex.Message);
                        continue;
                    }

                    foreach (var dir in subDirs)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var dirInfo = new DirectoryInfo(dir);
                            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (excludedDirs.Contains(dirInfo.Name)) continue;
                            stack.Push(dir);
                        }
                        catch (Exception ex)
                        {
                            errCount++;
                            if (errors.Count < 200) errors.Add(dir + " -> " + ex.Message);
                        }
                    }

                    IEnumerable<string> files;
                    try
                    {
                        files = Directory.EnumerateFiles(currentDir);
                    }
                    catch (Exception ex)
                    {
                        errCount++;
                        if (errors.Count < 200) errors.Add(currentDir + " -> " + ex.Message);
                        continue;
                    }

                    foreach (var file in files)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var fi = new FileInfo(file);
                            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (excludedFiles.Contains(fi.Name)) continue;

                            string rel = file;
                            if (file.StartsWith(baseForRel, StringComparison.OrdinalIgnoreCase))
                            {
                                rel = file.Substring(baseForRel.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            }

                            long sz = fi.Length;
                            totalBytes += sz;
                            results.Add(new ScannedFile
                            {
                                FullPath = file,
                                RelativePath = rel,
                                Size = sz,
                                LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks
                            });

                            if (progress != null && (results.Count % 250 == 0 || Math.Abs(Environment.TickCount - lastReportTick) > 250))
                            {
                                lastReportTick = Environment.TickCount;
                                ReportProgress(progress, new ProgressInfo
                                {
                                    Stage = "Discovering files",
                                    Percent = 0,
                                    ProcessedItems = results.Count,
                                    TotalItems = 0,
                                    ProcessedBytes = totalBytes,
                                    TotalBytes = 0,
                                    CurrentPath = currentDir,
                                    Message = string.Format("Found {0:N0} files...", results.Count)
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            errCount++;
                            if (errors.Count < 200) errors.Add(file + " -> " + ex.Message);
                        }
                    }
                }
            }

            accessErrors = errCount;
            errorMessages = errors;
            return results;
        }

        public static DuplicateScanResult FindDuplicates(
            string[] roots,
            string[] extraExcludedDirs,
            bool includeEmptyFiles,
            int maxThreads)
        {
            return FindDuplicates(roots, extraExcludedDirs, includeEmptyFiles, maxThreads, CancellationToken.None, null);
        }

        public static DuplicateScanResult FindDuplicates(
            string[] roots,
            string[] extraExcludedDirs,
            bool includeEmptyFiles,
            int maxThreads,
            CancellationToken token,
            Action<ProgressInfo> progress)
        {
            if (maxThreads < 1) maxThreads = 1;
            long accessErrors;
            List<string> errorMessages;

            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Discovering files",
                Percent = 5,
                Message = "Walking folders and collecting file sizes..."
            });

            var allFiles = WalkFiles(
                roots,
                extraExcludedDirs,
                new[] { "nas_master_index.csv", ".nas_master_index.csv" },
                out accessErrors,
                out errorMessages,
                token,
                progress);

            token.ThrowIfCancellationRequested();

            long totalBytes = 0;
            long emptySkipped = 0;
            var candidateFiles = new List<ScannedFile>(allFiles.Count);

            foreach (var f in allFiles)
            {
                totalBytes += f.Size;
                if (f.Size == 0 && !includeEmptyFiles)
                {
                    emptySkipped++;
                    continue;
                }
                candidateFiles.Add(f);
            }

            // Stage 1: Group by file size
            var sizeGroups = candidateFiles
                .GroupBy(f => f.Size)
                .Where(g => g.Count() > 1)
                .SelectMany(g => g)
                .ToList();

            var syncErrors = new ConcurrentBag<string>();
            var po = new ParallelOptions { MaxDegreeOfParallelism = maxThreads, CancellationToken = token };

            // Stage 2: Quick head+tail hash for same-size candidates
            long quickDone = 0;
            long quickTotal = sizeGroups.Count;
            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Checking matching sizes",
                Percent = 25,
                ProcessedItems = 0,
                TotalItems = quickTotal,
                Message = string.Format("Sampling {0:N0} files with matching sizes...", quickTotal)
            });

            if (quickTotal > 0)
            {
                Parallel.ForEach(sizeGroups, po, file =>
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        file.QuickHash = ComputeQuickHash(file.FullPath, file.Size);
                    }
                    catch (Exception ex)
                    {
                        syncErrors.Add(file.FullPath + " -> " + ex.Message);
                        file.QuickHash = null;
                    }
                    long done = Interlocked.Increment(ref quickDone);
                    if (done % 25 == 0 || done == quickTotal)
                    {
                        double pct = 25.0 + (35.0 * done / Math.Max(1, quickTotal));
                        ReportProgress(progress, new ProgressInfo
                        {
                            Stage = "Checking matching sizes",
                            Percent = pct,
                            ProcessedItems = done,
                            TotalItems = quickTotal,
                            CurrentPath = file.FullPath,
                            Message = string.Format("Quick-checked {0:N0} of {1:N0} candidates", done, quickTotal)
                        });
                    }
                });
            }

            token.ThrowIfCancellationRequested();

            var quickMatches = sizeGroups
                .Where(f => !string.IsNullOrEmpty(f.QuickHash))
                .GroupBy(f => f.Size + "|" + f.QuickHash)
                .Where(g => g.Count() > 1)
                .SelectMany(g => g)
                .ToList();

            // Stage 3: Full SHA-256 verification for quick-hash matches
            long fullDone = 0;
            long fullTotal = quickMatches.Count;
            long fullBytesTotal = 0;
            foreach (var qm in quickMatches) fullBytesTotal += qm.Size;
            long fullBytesDone = 0;

            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Verifying exact duplicates",
                Percent = 60,
                ProcessedItems = 0,
                TotalItems = fullTotal,
                TotalBytes = fullBytesTotal,
                Message = string.Format("Verifying exact content on {0:N0} candidate files...", fullTotal)
            });

            if (fullTotal > 0)
            {
                Parallel.ForEach(quickMatches, po, file =>
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (file.Size <= 131072)
                        {
                            file.Sha256 = file.QuickHash;
                        }
                        else
                        {
                            file.Sha256 = ComputeSha256(file.FullPath, token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        syncErrors.Add(file.FullPath + " -> " + ex.Message);
                        file.Sha256 = null;
                    }

                    long done = Interlocked.Increment(ref fullDone);
                    long bytesDone = Interlocked.Add(ref fullBytesDone, file.Size);
                    if (done % 10 == 0 || done == fullTotal)
                    {
                        double pct = 60.0 + (38.0 * done / Math.Max(1, fullTotal));
                        ReportProgress(progress, new ProgressInfo
                        {
                            Stage = "Verifying exact duplicates",
                            Percent = pct,
                            ProcessedItems = done,
                            TotalItems = fullTotal,
                            ProcessedBytes = bytesDone,
                            TotalBytes = fullBytesTotal,
                            CurrentPath = file.FullPath,
                            Message = string.Format("Verified {0:N0} of {1:N0} files", done, fullTotal)
                        });
                    }
                });
            }

            foreach (var err in syncErrors)
            {
                accessErrors++;
                if (errorMessages.Count < 200) errorMessages.Add(err);
            }

            var exactGroups = quickMatches
                .Where(f => !string.IsNullOrEmpty(f.Sha256))
                .GroupBy(f => f.Size + "|" + f.Sha256)
                .Where(g => g.Count() > 1)
                .Select(g =>
                {
                    var list = g.OrderBy(x => x.FullPath, StringComparer.OrdinalIgnoreCase).ToList();
                    long sz = list[0].Size;
                    return new DuplicateGroup
                    {
                        SizeBytes = sz,
                        Sha256 = list[0].Sha256,
                        FileCount = list.Count,
                        WastedBytes = sz * (list.Count - 1),
                        Files = list
                    };
                })
                .OrderByDescending(g => g.WastedBytes)
                .ToList();

            int gid = 1;
            long totalDupFiles = 0;
            long totalWasted = 0;
            foreach (var grp in exactGroups)
            {
                grp.GroupId = gid++;
                totalDupFiles += (grp.FileCount - 1);
                totalWasted += grp.WastedBytes;
            }

            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Completed",
                Percent = 100,
                ProcessedItems = allFiles.Count,
                TotalItems = allFiles.Count,
                ProcessedBytes = totalBytes,
                TotalBytes = totalBytes,
                Message = string.Format("Found {0:N0} duplicate groups", exactGroups.Count)
            });

            return new DuplicateScanResult
            {
                TotalFilesScanned = allFiles.Count,
                TotalBytesScanned = totalBytes,
                EmptyFilesSkipped = emptySkipped,
                AccessErrors = accessErrors,
                ErrorMessages = errorMessages,
                Groups = exactGroups,
                TotalDuplicateFiles = totalDupFiles,
                TotalWastedBytes = totalWasted
            };
        }

        public static List<IndexEntry> LoadMasterIndex(string indexPath)
        {
            var list = new List<IndexEntry>();
            if (!File.Exists(indexPath)) return list;

            using (var fs = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
            {
                string header = reader.ReadLine();
                if (header == null) return list;

                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var cols = ParseCsvLine(line);
                    if (cols.Count < 4) continue;

                    long size;
                    long ticks;
                    if (!long.TryParse(cols[1], out size)) continue;
                    if (!long.TryParse(cols[2], out ticks)) continue;

                    list.Add(new IndexEntry
                    {
                        RelativePath = cols[0],
                        Size = size,
                        LastWriteUtcTicks = ticks,
                        Sha256 = cols[3]
                    });
                }
            }
            return list;
        }

        public static void SaveMasterIndex(string indexPath, IEnumerable<IndexEntry> entries)
        {
            string dir = Path.GetDirectoryName(indexPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = indexPath + ".tmp";
            using (var writer = new StreamWriter(tempPath, false, new UTF8Encoding(true)))
            {
                writer.WriteLine("RelativePath,Size,LastWriteUtcTicks,Sha256");
                foreach (var e in entries.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
                {
                    writer.Write(EscapeCsv(e.RelativePath));
                    writer.Write(',');
                    writer.Write(e.Size);
                    writer.Write(',');
                    writer.Write(e.LastWriteUtcTicks);
                    writer.Write(',');
                    writer.WriteLine(EscapeCsv(e.Sha256 ?? ""));
                }
            }

            if (File.Exists(indexPath))
            {
                File.Replace(tempPath, indexPath, null);
            }
            else
            {
                File.Move(tempPath, indexPath);
            }
        }

        public static IndexUpdateResult BuildOrUpdateMasterIndex(
            string rootPath,
            string indexPath,
            string[] extraExcludedDirs,
            int maxThreads,
            bool hashAllFiles)
        {
            return BuildOrUpdateMasterIndex(
                rootPath,
                indexPath,
                extraExcludedDirs,
                maxThreads,
                hashAllFiles,
                CancellationToken.None,
                null);
        }

        public static IndexUpdateResult BuildOrUpdateMasterIndex(
            string rootPath,
            string indexPath,
            string[] extraExcludedDirs,
            int maxThreads,
            bool hashAllFiles,
            CancellationToken token,
            Action<ProgressInfo> progress)
        {
            if (maxThreads < 1) maxThreads = 1;

            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Loading existing catalog",
                Percent = 5,
                Message = "Reading existing Drive Catalog..."
            });

            var oldEntries = LoadMasterIndex(indexPath);
            var oldMap = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in oldEntries)
            {
                if (!oldMap.ContainsKey(e.RelativePath))
                    oldMap[e.RelativePath] = e;
            }

            long accessErrors;
            List<string> errorMessages;
            var currentFiles = WalkFiles(
                new[] { rootPath },
                extraExcludedDirs,
                new[] { "nas_master_index.csv", ".nas_master_index.csv", Path.GetFileName(indexPath) },
                out accessErrors,
                out errorMessages,
                token,
                progress);

            token.ThrowIfCancellationRequested();

            int reused = 0;
            var toHash = new List<ScannedFile>();
            var finalEntries = new ConcurrentBag<IndexEntry>();
            long totalBytes = 0;
            long toHashBytes = 0;

            foreach (var f in currentFiles)
            {
                totalBytes += f.Size;
                IndexEntry prev;
                if (oldMap.TryGetValue(f.RelativePath, out prev) &&
                    prev.Size == f.Size &&
                    prev.LastWriteUtcTicks == f.LastWriteUtcTicks &&
                    (!hashAllFiles || !string.IsNullOrEmpty(prev.Sha256)))
                {
                    reused++;
                    finalEntries.Add(prev);
                }
                else
                {
                    toHash.Add(f);
                    toHashBytes += f.Size;
                }
            }

            int hashErrors = 0;
            int newlyHashed = 0;

            if (hashAllFiles)
            {
                long doneCount = 0;
                long totalToHash = toHash.Count;
                long doneBytes = 0;

                ReportProgress(progress, new ProgressInfo
                {
                    Stage = "Computing exact hashes",
                    Percent = 35,
                    ProcessedItems = 0,
                    TotalItems = totalToHash,
                    TotalBytes = toHashBytes,
                    Message = string.Format("Reused {0:N0} unchanged files; hashing {1:N0} files...", reused, totalToHash)
                });

                if (totalToHash > 0)
                {
                    var po = new ParallelOptions { MaxDegreeOfParallelism = maxThreads, CancellationToken = token };
                    Parallel.ForEach(toHash, po, f =>
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            string hash = ComputeSha256(f.FullPath, token);
                            finalEntries.Add(new IndexEntry
                            {
                                RelativePath = f.RelativePath,
                                Size = f.Size,
                                LastWriteUtcTicks = f.LastWriteUtcTicks,
                                Sha256 = hash
                            });
                            Interlocked.Increment(ref newlyHashed);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            Interlocked.Increment(ref hashErrors);
                        }

                        long cur = Interlocked.Increment(ref doneCount);
                        long curBytes = Interlocked.Add(ref doneBytes, f.Size);
                        if (cur % 25 == 0 || cur == totalToHash)
                        {
                            double pct = 35.0 + (60.0 * cur / Math.Max(1, totalToHash));
                            ReportProgress(progress, new ProgressInfo
                            {
                                Stage = "Computing exact hashes",
                                Percent = pct,
                                ProcessedItems = cur,
                                TotalItems = totalToHash,
                                ProcessedBytes = curBytes,
                                TotalBytes = toHashBytes,
                                CurrentPath = f.FullPath,
                                Message = string.Format("Hashed {0:N0} of {1:N0} files...", cur, totalToHash)
                            });
                        }
                    });
                }
            }
            else
            {
                foreach (var f in toHash)
                {
                    token.ThrowIfCancellationRequested();
                    finalEntries.Add(new IndexEntry
                    {
                        RelativePath = f.RelativePath,
                        Size = f.Size,
                        LastWriteUtcTicks = f.LastWriteUtcTicks,
                        Sha256 = ""
                    });
                    newlyHashed++;
                }
            }

            token.ThrowIfCancellationRequested();

            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Saving catalog",
                Percent = 96,
                Message = "Saving Drive Catalog atomically..."
            });

            SaveMasterIndex(indexPath, finalEntries);

            var currentPathSet = new HashSet<string>(currentFiles.Select(x => x.RelativePath), StringComparer.OrdinalIgnoreCase);
            int removed = oldMap.Keys.Count(k => !currentPathSet.Contains(k));

            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Completed",
                Percent = 100,
                ProcessedItems = finalEntries.Count,
                TotalItems = finalEntries.Count,
                ProcessedBytes = totalBytes,
                TotalBytes = totalBytes,
                Message = string.Format("Catalog ready ({0:N0} files)", finalEntries.Count)
            });

            return new IndexUpdateResult
            {
                TotalFiles = finalEntries.Count,
                ReusedFromIndex = reused,
                NewlyHashed = newlyHashed,
                RemovedMissing = removed,
                Errors = (int)accessErrors + hashErrors,
                TotalBytes = totalBytes
            };
        }

        public static List<IncomingCheckItem> CheckIncomingAgainstIndex(
            string sourceRoot,
            string indexPath,
            string[] extraExcludedDirs)
        {
            return CheckIncomingAgainstIndex(sourceRoot, indexPath, extraExcludedDirs, null, false, CancellationToken.None, null);
        }

        public static List<IncomingCheckItem> CheckIncomingAgainstIndex(
            string sourceRoot,
            string indexPath,
            string[] extraExcludedDirs,
            string targetRootForLazyHash,
            bool saveUpdatedHashes)
        {
            return CheckIncomingAgainstIndex(sourceRoot, indexPath, extraExcludedDirs, targetRootForLazyHash, saveUpdatedHashes, CancellationToken.None, null);
        }

        public static List<IncomingCheckItem> CheckIncomingAgainstIndex(
            string sourceRoot,
            string indexPath,
            string[] extraExcludedDirs,
            string targetRootForLazyHash,
            bool saveUpdatedHashes,
            CancellationToken token,
            Action<ProgressInfo> progress)
        {
            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Loading Drive Catalog",
                Percent = 5,
                Message = "Loading Drive Catalog (no full SSD scan needed)..."
            });

            var masterEntries = LoadMasterIndex(indexPath);
            var knownSizes = new HashSet<long>();
            var hashToPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var unhashedBySize = new Dictionary<long, List<IndexEntry>>();

            foreach (var entry in masterEntries)
            {
                knownSizes.Add(entry.Size);
                if (!string.IsNullOrEmpty(entry.Sha256))
                {
                    if (!hashToPath.ContainsKey(entry.Sha256))
                        hashToPath[entry.Sha256] = entry.RelativePath;
                }
                else
                {
                    List<IndexEntry> list;
                    if (!unhashedBySize.TryGetValue(entry.Size, out list))
                    {
                        list = new List<IndexEntry>();
                        unhashedBySize[entry.Size] = list;
                    }
                    list.Add(entry);
                }
            }

            bool hasTargetRoot = !string.IsNullOrEmpty(targetRootForLazyHash) && Directory.Exists(targetRootForLazyHash);
            bool indexDirty = false;

            long accessErrors;
            List<string> errorMessages;
            var incomingFiles = WalkFiles(
                new[] { sourceRoot },
                extraExcludedDirs,
                new[] { "nas_master_index.csv", ".nas_master_index.csv" },
                out accessErrors,
                out errorMessages,
                token,
                progress);

            token.ThrowIfCancellationRequested();

            var results = new List<IncomingCheckItem>(incomingFiles.Count);
            var batchHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var incomingSizeCounts = new Dictionary<long, int>();
            foreach (var f in incomingFiles)
            {
                int cnt;
                incomingSizeCounts.TryGetValue(f.Size, out cnt);
                incomingSizeCounts[f.Size] = cnt + 1;
            }

            long totalIncoming = incomingFiles.Count;
            long checkedCount = 0;

            foreach (var f in incomingFiles.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                checkedCount++;

                var item = new IncomingCheckItem
                {
                    SourceFullPath = f.FullPath,
                    SourceRelativePath = f.RelativePath,
                    Size = f.Size,
                    LastWriteUtcTicks = f.LastWriteUtcTicks
                };

                if (IsFileLockedOrInUse(f.FullPath))
                {
                    item.Status = "InUse";
                    item.ErrorMessage = "File is currently open/locked (possible active upload)";
                    results.Add(item);
                    continue;
                }

                if (f.Size == 0)
                {
                    item.Status = "New";
                    item.Sha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
                    results.Add(item);
                    continue;
                }

                bool needHash = knownSizes.Contains(f.Size) || incomingSizeCounts[f.Size] > 1;
                if (!needHash)
                {
                    item.Status = "New";
                    item.Sha256 = "";
                    results.Add(item);
                }
                else
                {
                    try
                    {
                        string hash = ComputeSha256(f.FullPath, token);
                        item.Sha256 = hash;

                        string existingDestPath;
                        if (!hashToPath.TryGetValue(hash, out existingDestPath))
                        {
                            List<IndexEntry> pendingList;
                            if (unhashedBySize.TryGetValue(f.Size, out pendingList) && pendingList.Count > 0)
                            {
                                if (hasTargetRoot)
                                {
                                    foreach (var pending in pendingList)
                                    {
                                        token.ThrowIfCancellationRequested();
                                        try
                                        {
                                            string targetFull = Path.Combine(targetRootForLazyHash, pending.RelativePath);
                                            if (File.Exists(targetFull))
                                            {
                                                pending.Sha256 = ComputeSha256(targetFull, token);
                                                if (!hashToPath.ContainsKey(pending.Sha256))
                                                    hashToPath[pending.Sha256] = pending.RelativePath;
                                                indexDirty = true;
                                            }
                                        }
                                        catch (OperationCanceledException)
                                        {
                                            throw;
                                        }
                                        catch { }
                                    }
                                    pendingList.Clear();
                                    hashToPath.TryGetValue(hash, out existingDestPath);
                                }
                                else
                                {
                                    item.Status = "NeedsTargetCheck";
                                    item.ExistingMatchPath = pendingList[0].RelativePath;
                                    results.Add(item);
                                    continue;
                                }
                            }
                        }

                        string existingBatchPath;
                        if (!string.IsNullOrEmpty(existingDestPath))
                        {
                            item.Status = "DuplicateOnDestination";
                            item.ExistingMatchPath = existingDestPath;
                        }
                        else if (batchHashes.TryGetValue(hash, out existingBatchPath))
                        {
                            item.Status = "DuplicateInBatch";
                            item.ExistingMatchPath = existingBatchPath;
                        }
                        else
                        {
                            item.Status = "New";
                            batchHashes[hash] = f.RelativePath;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        item.Status = "Error";
                        item.ErrorMessage = ex.Message;
                    }

                    results.Add(item);
                }

                if (progress != null && (checkedCount % 25 == 0 || checkedCount == totalIncoming))
                {
                    double pct = 30.0 + (68.0 * checkedCount / Math.Max(1, totalIncoming));
                    ReportProgress(progress, new ProgressInfo
                    {
                        Stage = "Checking incoming files",
                        Percent = pct,
                        ProcessedItems = checkedCount,
                        TotalItems = totalIncoming,
                        CurrentPath = f.RelativePath,
                        Message = string.Format("Checked {0:N0} of {1:N0} files", checkedCount, totalIncoming)
                    });
                }
            }

            if (indexDirty && saveUpdatedHashes)
            {
                SaveMasterIndex(indexPath, masterEntries);
            }

            ReportProgress(progress, new ProgressInfo
            {
                Stage = "Completed",
                Percent = 100,
                ProcessedItems = totalIncoming,
                TotalItems = totalIncoming,
                Message = string.Format("Checked {0:N0} files", totalIncoming)
            });

            return results;
        }

        public static IndexEntry CopyAndHashFile(string sourcePath, string destPath, string relativePathInIndex, bool overwrite)
        {
            return CopyAndHashFileSafe(sourcePath, destPath, relativePathInIndex, overwrite, CancellationToken.None, null);
        }

        public static IndexEntry CopyAndHashFileSafe(
            string sourcePath,
            string destPath,
            string relativePathInIndex,
            bool overwrite,
            CancellationToken token,
            Action<long, long> onChunk)
        {
            string destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            if (!overwrite && File.Exists(destPath))
            {
                throw new IOException("Destination file already exists: " + destPath);
            }

            var srcInfo = new FileInfo(sourcePath);
            long totalLen = srcInfo.Length;
            DateTime writeUtcBefore = srcInfo.LastWriteTimeUtc;

            string partPath = destPath + ".part_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string shaHex;

            try
            {
                using (var sha = SHA256.Create())
                using (var inStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, FileOptions.SequentialScan))
                using (var outStream = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1048576))
                {
                    byte[] buffer = new byte[1048576];
                    int bytesRead;
                    long copied = 0;
                    while ((bytesRead = inStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        sha.TransformBlock(buffer, 0, bytesRead, null, 0);
                        outStream.Write(buffer, 0, bytesRead);
                        copied += bytesRead;
                        if (onChunk != null)
                        {
                            try { onChunk(copied, totalLen); } catch { }
                        }
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    shaHex = BytesToHex(sha.Hash);
                }

                // Verify source was not mutated mid-copy
                var srcAfter = new FileInfo(sourcePath);
                if (srcAfter.Length != totalLen || srcAfter.LastWriteTimeUtc != writeUtcBefore)
                {
                    throw new IOException("Source file changed while copying (possible active upload).");
                }

                File.SetLastWriteTimeUtc(partPath, writeUtcBefore);

                if (File.Exists(destPath))
                {
                    if (!overwrite)
                    {
                        throw new IOException("Destination file already exists: " + destPath);
                    }
                    File.Delete(destPath);
                }
                File.Move(partPath, destPath);
            }
            catch
            {
                try
                {
                    if (File.Exists(partPath)) File.Delete(partPath);
                }
                catch { }
                throw;
            }

            return new IndexEntry
            {
                RelativePath = relativePathInIndex,
                Size = totalLen,
                LastWriteUtcTicks = writeUtcBefore.Ticks,
                Sha256 = shaHex
            };
        }

        public static int UpsertMasterIndexEntries(string indexPath, IEnumerable<IndexEntry> newEntries)
        {
            var existing = LoadMasterIndex(indexPath);
            var map = new Dictionary<string, IndexEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in existing)
            {
                map[e.RelativePath] = e;
            }
            int addedOrUpdated = 0;
            foreach (var ne in newEntries)
            {
                map[ne.RelativePath] = ne;
                addedOrUpdated++;
            }
            SaveMasterIndex(indexPath, map.Values);
            return addedOrUpdated;
        }

        private static string EscapeCsv(string value)
        {
            if (value == null) return "";
            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            {
                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }
            return value;
        }

        private static List<string> ParseCsvLine(string line)
        {
            var cols = new List<string>();
            var sb = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                else
                {
                    if (c == ',')
                    {
                        cols.Add(sb.ToString());
                        sb.Length = 0;
                    }
                    else if (c == '"')
                    {
                        inQuotes = true;
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
            }
            cols.Add(sb.ToString());
            return cols;
        }
    }
}
