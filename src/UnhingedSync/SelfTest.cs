using System.IO;
using System.Text.Json;
using UnhingedSync.Services;

namespace UnhingedSync;

/// <summary>
/// Exercises every service against the real machine and writes a JSON report.
/// Run with: UnhingedSync.exe --selftest [outputPath]
/// </summary>
public static class SelfTest
{
    /// <summary>Synthetic records only, so nothing is ever written to the real bucket.</summary>
    private static List<string> TeamEngineCases()
    {
        var wrong = new List<string>();
        var floor = new Models.EngineConfig { ExpectedBuildId = "60738873" };

        Models.EngineInfo Local(string id, string version = "5.9.0") => new() { BuildId = id, Version = version };
        Models.BuildRecord Built(string id, string version = "5.9.0", string status = "success") =>
            new() { EngineBuildId = id, EngineVersion = version, Status = status, ZipName = "x.zip" };

        void Expect(string name, EngineStanding expected, string local, params Models.BuildRecord[] records)
        {
            var actual = TeamEngine.Resolve(floor, records, "5.9", Local(local)).Compare(floor, Local(local));
            if (actual != expected) wrong.Add($"{name}: expected {expected}, got {actual}");
        }

        Expect("newer than the floor, nothing published", EngineStanding.Newer, "61469031");
        Expect("behind the floor", EngineStanding.Older, "60000000");
        Expect("behind a teammate", EngineStanding.Older, "60738873", Built("61469031"));
        Expect("level with a teammate", EngineStanding.Match, "61469031", Built("61469031"), Built("60738873"));
        Expect("patch release, same BuildId", EngineStanding.Match, "61469031", Built("61469031", "5.9.1"));
        Expect("short source BuildId is older", EngineStanding.Older, "9391");
        Expect("failed build ignored", EngineStanding.Match, "60738873", Built("61469031", status: "failed"));
        Expect("other minor ignored", EngineStanding.Match, "60738873", Built("99999999", "5.8.3"));
        return wrong;
    }

    public static async Task<int> RunAsync(string? outputPath)
    {
        outputPath ??= Path.Combine(Path.GetTempPath(), "unhingedsync-selftest.json");
        var results = new List<object>();
        var failures = 0;

        void Record(string name, bool ok, object? detail)
        {
            if (!ok) failures++;
            results.Add(new { check = name, ok, detail });
        }

        // --- config -------------------------------------------------------------
        Models.AppConfig? config = null;
        try
        {
            config = ConfigLoader.Load();
            Record("config.load", true, new
            {
                config.ProjectRoot,
                config.EditorTarget,
                storageConfigured = config.Storage.IsConfigured,
                bucket = config.Storage.Bucket,
                expectedBuildId = config.Engine.ExpectedBuildId
            });
        }
        catch (Exception e)
        {
            Record("config.load", false, e.Message);
        }

        // --- known projects -----------------------------------------------------
        try
        {
            var known = ConfigLoader.GetKnownProjects();
            Record("projects.known", known.Count > 0, new
            {
                count = known.Count,
                projects = known,
                localConfig = ConfigLoader.LocalConfigPath
            });
        }
        catch (Exception e)
        {
            Record("projects.known", false, e.Message);
        }

        // --- engine -------------------------------------------------------------
        Models.EngineInfo? engine = null;
        if (config is not null)
        {
            try
            {
                engine = EngineLocator.Locate(config);
                Record("engine.locate", true, new
                {
                    engine.InstallDir, engine.Version, engine.BuildId,
                    engine.Changelist, engine.CompatibleChangelist,
                    againstConfigFloor = new TeamEngine(config.Engine.ExpectedBuildId, "", "")
                        .Compare(config.Engine, engine).ToString()
                });
            }
            catch (Exception e)
            {
                Record("engine.locate", false, e.Message);
            }
        }

        // --- which engine build the team is on ----------------------------------
        {
            var wrong = TeamEngineCases();
            Record("engine.teamRule", wrong.Count == 0, new { wrong });
        }

        // --- engines available for the selector ---------------------------------
        try
        {
            var installed = EngineLocator.EnumerateInstalled();
            Record("engine.installed", installed.Count > 0, new
            {
                count = installed.Count,
                engines = installed.Select(e => new { e.Version, e.BuildId, e.InstallDir }),
                association = config is not null
                    ? EngineLocator.ReadEngineAssociation(config.ProjectRoot, config.ProjectFile)
                    : null
            });
        }
        catch (Exception e)
        {
            Record("engine.installed", false, e.Message);
        }

        // --- embedded scripts ---------------------------------------------------
        try
        {
            var missing = EmbeddedScripts.Missing();
            Record("scripts.embedded", missing.Count == 0, new
            {
                version = EmbeddedScripts.Version,
                extractedTo = EmbeddedScripts.Directory,
                missing
            });
        }
        catch (Exception e)
        {
            Record("scripts.embedded", false, e.Message);
        }

        // --- diversion ----------------------------------------------------------
        if (config is not null)
        {
            try
            {
                var dv = new DvCli(config.ProjectRoot);
                var commit = await dv.GetWorkspaceCommitAsync();
                var branch = await dv.GetBranchAsync();
                var log = await dv.GetLogAsync(10);

                Record("dv.workspaceCommit", true, commit);
                Record("dv.branch", true, branch);
                Record("dv.log", log.Count > 0, new
                {
                    count = log.Count,
                    newest = log.FirstOrDefault() is { } c
                        ? new { c.CommitId, c.Ordinal, c.AuthorEmail, date = c.Date?.ToString("o"), c.Message }
                        : null,
                    allParsedOrdinals = log.All(x => x.Ordinal > 0),
                    allParsedDates = log.All(x => x.Date is not null)
                });
            }
            catch (Exception e)
            {
                Record("dv", false, e.Message);
            }
        }

        // --- build store --------------------------------------------------------
        if (config is not null)
        {
            try
            {
                using var store = new BuildStore(config);
                var records = store.IsConfigured ? await store.ReadAllAsync() : [];
                Record("store.read", store.IsConfigured, new
                {
                    store.Description,
                    configured = store.IsConfigured,
                    reachable = store.LastKnownReachable,
                    cacheDir = store.CacheDir,
                    cacheMegabytes = Math.Round(store.CacheBytes() / 1024.0 / 1024.0, 1),
                    recordCount = records.Count,
                    fetchable = records.Count(r => r.IsFetchable),
                    // Per-record status exposes the reconcile rule: a record claiming success
                    // whose payload is no longer in the bucket must read as expired.
                    reconciled = records.Select(r => new
                    {
                        r.CommitId, r.Status, r.ZipName, r.ZipBytes, r.IsFetchable
                    }).ToList(),
                    claimOnNewest = records.FirstOrDefault() is { } n
                        ? await store.ActiveClaimByAsync(n.CommitOrdinal.ToString(), TimeSpan.FromMinutes(90))
                        : null
                });
            }
            catch (Exception e)
            {
                Record("store.read", false, e.Message);
            }
        }

        // --- installed marker ---------------------------------------------------
        if (config is not null)
        {
            try
            {
                var installed = new BinaryInstaller(config).ReadInstalled();
                Record("installer.readInstalled", true, installed is null
                    ? "no binaries installed by UnhingedSync yet"
                    : new { installed.CommitId, installed.EngineBuildId, fileCount = installed.Files.Count });
            }
            catch (Exception e)
            {
                Record("installer.readInstalled", false, e.Message);
            }
        }

        // --- local build capability --------------------------------------------
        if (config is not null && engine is not null)
        {
            try
            {
                var capability = new LocalBuilder(config).CanBuild(engine);
                Record("builder.canBuild", true, new { capability.CanBuild, capability.Reason });
            }
            catch (Exception e)
            {
                Record("builder.canBuild", false, e.Message);
            }
        }

        var report = new
        {
            generatedUtc = DateTimeOffset.UtcNow.ToString("o"),
            machine = Environment.MachineName,
            failures,
            checks = results
        };

        await File.WriteAllTextAsync(outputPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

        // Every other diagnostic mode prints; this one silently wrote a file and left the
        // caller staring at nothing. A summary rather than the whole report, because this
        // one is long, with the failures spelled out since those are the reason to run it.
        Console.Error.WriteLine($"{results.Count - failures}/{results.Count} checks passed.");
        foreach (var result in results)
        {
            var line = JsonSerializer.SerializeToElement(result);
            if (line.TryGetProperty("ok", out var okValue) && !okValue.GetBoolean())
            {
                var name = line.TryGetProperty("check", out var c) ? c.GetString() : "?";
                var detail = line.TryGetProperty("detail", out var d) ? d.ToString() : "";
                Console.Error.WriteLine($"  FAILED  {name}: {detail}");
            }
        }
        Console.Error.WriteLine($"Full report: {outputPath}");

        return failures == 0 ? 0 : 1;
    }
}
