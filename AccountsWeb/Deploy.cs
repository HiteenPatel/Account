using System.Diagnostics;
using System.Text;

// Choose-what-goes-live, used from the UAT site.
// Every saved change (git commit) on the working branch that is not on the "live" branch yet is listed.
// Deploying applies only the chosen changes onto the "live" branch in a separate copy of the code
// (folder live-src), builds that copy into publish-live-next and hands it to deploy-live.bat,
// which swaps it into publish-live and restarts LIVE. Nothing chosen = nothing changes on live.
static class Deploy
{
    public const string LiveBranch = "live";
    static readonly SemaphoreSlim Gate = new(1, 1);

    public record Change(string Sha, string Short, string Date, string Author, string Title, List<string> Files);
    public record Pending(string Branch, List<Change> Changes, List<string> NotSaved, string? LiveAt);

    static (int code, string output) Run(string exe, string args, string dir, int timeoutMs = 600_000)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, (so.Result + se.Result).Trim());
    }
    static (int code, string output) Git(string dir, string args) => Run("git", args, dir);

    // The "live" branch starts at the current saved state the first time this is used
    static void EnsureLiveBranch(string repo)
    {
        if (Git(repo, $"rev-parse --verify --quiet refs/heads/{LiveBranch}").code != 0)
            Git(repo, $"branch {LiveBranch} HEAD");
    }

    public static Pending List(string repo)
    {
        EnsureLiveBranch(repo);
        var branch = Git(repo, "rev-parse --abbrev-ref HEAD").output;
        // Changes on this branch whose content is not on live yet (already-deployed ones are left out even if re-applied)
        var log = Git(repo, $"log --reverse --no-merges --cherry-pick --right-only --format=%H%x1f%h%x1f%ad%x1f%an%x1f%s \"--date=format:%d-%m-%Y %H:%M\" {LiveBranch}...HEAD").output;
        var changes = new List<Change>();
        foreach (var line in log.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\x1f');
            if (f.Length < 5) continue;
            var files = Git(repo, $"show --name-only --format= {f[0]}").output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).ToList();
            changes.Add(new Change(f[0], f[1], f[2], f[3], f[4], files));
        }
        var notSaved = Git(repo, "status --porcelain").output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Length > 3 ? x[3..].Trim() : x).ToList();
        var liveAt = Git(repo, $"log -1 \"--format=%h %s\" {LiveBranch}").output;
        return new Pending(branch, changes, notSaved, liveAt);
    }

    // Apply the chosen changes onto live, build, and start the swap. Returns an error text or null.
    public static async Task<(string? error, string? log)> Ship(string repo, List<string> shas)
    {
        if (!await Gate.WaitAsync(0)) return ("A deploy is already running.", null);
        var log = new StringBuilder();
        try
        {
            EnsureLiveBranch(repo);
            var pending = List(repo).Changes;
            var chosen = pending.Where(c => shas.Contains(c.Sha)).ToList();   // keeps the order the changes were made in
            if (chosen.Count == 0) return ("Choose at least one change.", null);

            // Separate copy of the code on the live branch
            var src = Path.Combine(repo, "live-src");
            if (!Directory.Exists(Path.Combine(src, ".git")) && !File.Exists(Path.Combine(src, ".git")))
            {
                var add = Git(repo, $"worktree add \"{src}\" {LiveBranch}");
                log.AppendLine(add.output);
                if (add.code != 0) return ("Could not prepare the live copy of the code: " + add.output, log.ToString());
            }
            Git(src, "cherry-pick --abort");   // left over from an earlier failed attempt
            Git(src, $"reset --hard {LiveBranch}");
            var before = Git(src, "rev-parse HEAD").output;

            foreach (var c in chosen)
            {
                var pick = Git(src, $"cherry-pick -x {c.Sha}");
                log.AppendLine($"apply {c.Short} {c.Title}: {(pick.code == 0 ? "ok" : pick.output)}");
                if (pick.code != 0)
                {
                    Git(src, "cherry-pick --abort");
                    Git(src, $"reset --hard {before}");
                    return ($"Change {c.Short} \"{c.Title}\" does not fit on live without an earlier change you did not choose " +
                            "(it touches the same lines). Tick the earlier change too, or deploy it on its own first. Live was not changed.",
                            log.ToString());
                }
            }

            // The connection string is not in git: give the live copy the same settings file
            var settings = Path.Combine(repo, "AccountsWeb", "appsettings.json");
            if (File.Exists(settings)) File.Copy(settings, Path.Combine(src, "AccountsWeb", "appsettings.json"), true);

            var next = Path.Combine(repo, "publish-live-next");
            if (Directory.Exists(next)) Directory.Delete(next, true);
            var pub = Run("dotnet", $"publish -c Release -o \"{next}\" --artifacts-path \"{Path.Combine(repo, "live-build")}\" --nologo -v q",
                          Path.Combine(src, "AccountsWeb"));
            log.AppendLine("build: " + (pub.code == 0 ? "ok" : pub.output));
            if (pub.code != 0)
            {
                Git(src, $"reset --hard {before}");
                return ("The chosen changes do not build on their own (they need another change). Live was not changed.", log.ToString());
            }

            // live-src works on the live branch itself, so the branch now records what live has.
            // Swap the build in and restart live.
            var script = Path.Combine(repo, "deploy-live.bat");
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c start \"Deploy to LIVE\" /min cmd /c \"\"{script}\" publish-live-next\"")
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = repo });
            return (null, log.ToString());
        }
        finally { Gate.Release(); }
    }
}
