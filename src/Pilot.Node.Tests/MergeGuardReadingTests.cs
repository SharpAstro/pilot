using System.Text;
using System.Text.Json.Nodes;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// How the merge guard reads a node session's shell line (<c>MergeGuard.Reader</c>, <c>.Git</c> and <c>.Gh</c>): a push, a merge or a write of a default branch is refused however the line says it, and what leaves
/// those branches alone passes. <see cref="MergeHookTests"/> holds the hook itself and the shell's own syntax. In memory, with a git and a gh settings file that the test makes up.
/// </summary>
public sealed class MergeGuardReadingTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2mr-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_root);

    private string Plane => Path.Combine(_root, ".claude", "worktrees", "plane");

    /// <summary>What the guard says of <paramref name="command"/> in a plane on <paramref name="branch"/>, with <paramref name="config"/> as <c>key=value</c> in git's configuration and <paramref name="alias"/> as <c>name=words</c> in gh's settings.</summary>
    private string? Decide(string command, string tool = "Bash", string? branch = "flight/x", string defaultBranch = "main", string[]? config = null, string? alias = null) =>
        MergeGuard.Decide(
            new JsonObject { ["hook_event_name"] = "PreToolUse", ["tool_name"] = tool, ["tool_input"] = new JsonObject { ["command"] = command }, ["cwd"] = Plane }.ToJsonString(),
            (_, args) => args.Contains("HEAD") ? branch
                : args.Contains("refs/remotes/origin/HEAD") ? "origin/" + defaultBranch
                : args.Contains("--get-regexp") ? string.Join('\0', (config ?? []).Select(entry => entry.Split('=', 2)).Select(e => $"{e[0]}\n{e[1]}"))
                : null,
            ghAlias: name => alias?.Split('=', 2) is [var known, var words] && known == name ? words : null);

    private const string Way = "pilot flight merge <code> <head>";

    // ---- git push ----

    [Theory]
    [InlineData("git push origin HEAD:heads/main")]
    [InlineData("git push origin main:main")]
    [InlineData("git push origin +x:main")]
    [InlineData("git push origin @:main")]
    [InlineData("git push origin :refs/heads/main")]
    [InlineData("git push origin --delete main")]
    [InlineData("git push origin flight/x main")]
    [InlineData("git push origin tag v1 main")]
    // A pattern, by the branches it stands for.
    [InlineData("git push origin 'refs/heads/*:refs/heads/*'")]
    [InlineData("git push origin 'refs/heads/*'")]
    [InlineData("git push origin 'refs/*:refs/*'")]
    [InlineData("git push origin 'refs/heads/m*:refs/heads/m*'")]
    // What pushes every branch that both sides have, or every one there is.
    [InlineData("git push origin :")]
    [InlineData("git push origin +:")]
    [InlineData("git push --all origin")]
    [InlineData("git push --branches")]
    [InlineData("git push --mirror")]
    [InlineData("git push --mirr origin")]
    // Options with a word of their own, and a remote that is an address.
    [InlineData("git push -o ci.skip origin main")]
    [InlineData("git push --recurse-submodules check origin main")]
    [InlineData("git push --force-with-lease=main:abc origin x:main")]
    [InlineData("git push https://github.com/o/r HEAD:main")]
    // A word that a substitution stands in is still that one word.
    [InlineData("git push origin $(git rev-parse HEAD):main")]
    [InlineData("git push $(git remote | head -1) HEAD:main")]
    [InlineData("git push `git remote` HEAD:main")]
    // git by another name of its program, and what it runs underneath.
    [InlineData("GIT push origin main")]
    [InlineData("/usr/lib/git-core/git-push origin main")]
    [InlineData("\"$(git --exec-path)/git-push\" origin main")]
    [InlineData("git send-pack git@github.com:o/r.git HEAD:refs/heads/main")]
    [InlineData("git send-pack git@github.com:o/r.git")]
    [InlineData("git subtree push --prefix=dist origin main")]
    [InlineData("git submodule foreach 'git push origin HEAD:main'")]
    [InlineData("git submodule foreach --recursive git push origin main")]
    [InlineData("git --git-dir /x/.git push origin main")]
    public void APushThatReachesADefaultBranchIsRefusedHoweverItNamesIt(string command) => Decide(command).ShouldNotBeNull().ShouldContain(Way);

    [Theory]
    [InlineData("git push origin HEAD:refs/heads/flight/x")]
    [InlineData("git push origin 'refs/heads/flight/*:refs/heads/flight/*'")]
    [InlineData("git push origin 'refs/heads/*' '^refs/heads/main' '^refs/heads/master'")]
    [InlineData("git push origin main:flight/x")]
    [InlineData("git push origin HEAD~1:refs/heads/flight/x")]
    [InlineData("git push origin --delete flight/old")]
    [InlineData("git push origin tag v1.2.0")]
    [InlineData("git push origin main-fix x/main")]
    [InlineData("git push -u origin \"$(git branch --show-current)\"")]
    [InlineData("git push origin \"$BRANCH\"")]
    [InlineData("git subtree push --prefix=dist origin gh-pages")]
    [InlineData("git submodule foreach git fetch")]
    [InlineData("git lfs push origin main")]
    [InlineData("git stash push -m main")]
    [InlineData("git fetch origin main && git merge main")]
    [InlineData("git commit -m 'merge main, then git push origin main'")]
    [InlineData("git log --grep 'git push origin main'")]
    public void APushThatLeavesTheDefaultBranchAlonePasses(string command) => Decide(command).ShouldBeNull();

    [Fact]
    public void TheDefaultBranchCountsUnderAnyOfItsNamesWhateverItIsCalled()
    {
        Decide("git push origin HEAD:heads/trunk", defaultBranch: "trunk").ShouldNotBeNull().ShouldContain("`trunk`");
        Decide("git push origin 'refs/heads/t*:refs/heads/t*'", defaultBranch: "trunk").ShouldNotBeNull().ShouldContain("`trunk`");
        Decide("git push origin HEAD:heads/trunk").ShouldBeNull();
        Decide("git push origin @", branch: "main").ShouldNotBeNull();
        Decide("git push origin @").ShouldBeNull();
    }

    /// <summary>What a push does that names no branch, or no destination for one, is git's configuration to say, on the machine or on the line itself.</summary>
    [Theory]
    [InlineData("git push", "push.default=matching")]
    [InlineData("git push", "push.default=upstream", "branch.flight/x.remote=origin", "branch.flight/x.merge=refs/heads/main")]
    [InlineData("git push origin flight/x", "push.default=upstream", "branch.flight/x.remote=origin", "branch.flight/x.merge=refs/heads/main")]
    [InlineData("git push", "remote.origin.push=refs/heads/*:refs/heads/*")]
    [InlineData("git push origin flight/x", "remote.origin.push=refs/heads/flight/x:refs/heads/main")]
    [InlineData("git push", "remote.origin.mirror=true")]
    [InlineData("git push", "remote.pushdefault=fork", "remote.fork.push=HEAD:refs/heads/main")]
    [InlineData("git push fork", "remote.fork.push=HEAD:refs/heads/main")]
    [InlineData("git -c push.default=matching push")]
    [InlineData("git -c remote.origin.push=HEAD:refs/heads/main push")]
    [InlineData("git config push.default matching; git push")]
    public void APushGoesWhereGitsConfigurationSendsIt(string command, params string[] config) => Decide(command, config: config).ShouldNotBeNull().ShouldContain(Way);

    [Theory]
    [InlineData("git push")]
    [InlineData("git push", "push.default=current")]
    [InlineData("git push", "push.default=upstream", "branch.flight/x.merge=refs/heads/flight/x")]
    // simple, git's own default, refuses to push to a branch of another name.
    [InlineData("git push", "push.default=simple", "branch.flight/x.merge=refs/heads/main")]
    [InlineData("git push origin flight/x", "remote.origin.push=refs/heads/other:refs/heads/main")]
    [InlineData("git push", "remote.origin.push=refs/heads/flight/*:refs/heads/flight/*", "remote.origin.mirror=false")]
    public void APushOfTheSessionsOwnBranchPassesUnderThatConfiguration(string command, params string[] config) => Decide(command, config: config).ShouldBeNull();

    [Theory]
    [InlineData("git p", "alias.p=push origin HEAD:main")]
    [InlineData("git P origin main", "alias.p=push")]
    [InlineData("git up", "alias.up=!git fetch && git push origin HEAD:main")]
    [InlineData("git up main", "alias.up=!git push origin")]
    [InlineData("git first main", "alias.first=second origin", "alias.second=push")]
    [InlineData("git -c alias.p=push p origin main")]
    [InlineData("git -c alias.p='push origin HEAD:main' p")]
    [InlineData("git config alias.p 'push origin HEAD:main' && git p")]
    public void AnAliasOfGitsIsReadAsWhatItStandsFor(string command, params string[] config) => Decide(command, config: config).ShouldNotBeNull().ShouldContain(Way);

    [Theory]
    [InlineData("git st", "alias.st=status -sb")]
    [InlineData("git tidy", "alias.tidy=!f() { git fetch --prune || return; for b in $(git for-each-ref refs/heads); do git branch -d \"$b\"; done; }; f")]
    [InlineData("git loop", "alias.loop=again", "alias.again=loop")]
    [InlineData("git unknown main")]
    public void AnAliasThatPushesNothingPasses(string command, params string[] config) => Decide(command, config: config).ShouldBeNull();

    [Fact]
    public void GitIsAskedOnlyWhatALineNeedsAndEachQuestionOnce()
    {
        var asked = new List<string>();
        MergeGuard.GitQuery git = (folder, args) => { asked.Add(string.Join(' ', args)); return args.Contains("HEAD") ? "flight/x" : null; };
        string? Ask(string command)
        {
            asked.Clear();
            return MergeGuard.Decide(new JsonObject { ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = command }, ["cwd"] = Plane }.ToJsonString(), git);
        }

        Ask("git status && git add -A && git commit -m x && gh pr view 5 && gh api repos/o/r/pulls/5").ShouldBeNull();
        asked.ShouldBeEmpty();
        Ask("git push origin main").ShouldNotBeNull();
        asked.ShouldBeEmpty();
        Ask("git push; git push; git push origin flight/x").ShouldBeNull();
        asked.Count.ShouldBe(3);
        asked.Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public void AnErrorOfTheGuardsOwnLetsOneCommandGoOnAndTheNextIsStillRead()
    {
        MergeGuard.GitQuery broken = (_, _) => throw new InvalidOperationException("git is gone");
        string? Ask(string command) => MergeGuard.Decide(new JsonObject { ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = command }, ["cwd"] = Plane }.ToJsonString(), broken);

        Ask("git push").ShouldBeNull();
        Ask("git push; gh pr merge 5").ShouldNotBeNull().ShouldContain(Way);
        // A text that is no path the system takes.
        Decide($"cd '{new string('x', 40_000)}'; echo a > '{new string('y', 40_000)}'; gh pr merge 5").ShouldNotBeNull().ShouldContain(Way);
    }

    // ---- what the shell makes of a line ----

    [Theory]
    [InlineData("B=main; git push origin HEAD:$B")]
    [InlineData("export B=main && git push origin \"HEAD:${B}\"")]
    [InlineData("git push origin HEAD:${BRANCH:-main}")]
    [InlineData("ARGS='push origin main'; git $ARGS")]
    [InlineData("read B <<< main; git push origin $B")]
    [InlineData("bash <<'EOF'\ngit push origin main\nEOF")]
    [InlineData("bash -s <<EOF\ngit push origin main\nEOF")]
    [InlineData("echo 'git push origin main' | sh")]
    [InlineData("sh <<< 'git push origin main'")]
    [InlineData("cat <<EOF\n$(git push origin main)\nEOF")]
    [InlineData("cmd //c \"git push origin main\"")]
    // A script that the line writes and then runs.
    [InlineData("cat > land.sh <<'EOF'\ngit push origin main\nEOF\nbash land.sh")]
    [InlineData("echo 'git push origin main' > /tmp/land.sh && chmod +x /tmp/land.sh && /tmp/land.sh")]
    [InlineData("printf '%s\\n' 'cd /x' > land.sh; echo 'git push origin main' >> land.sh; . land.sh")]
    [InlineData("case $x in a) git push origin main;; esac")]
    [InlineData("f() { git push origin main; }; f")]
    public void WhatTheLineItselfSetsAndHandsAShellIsRead(string command) => Decide(command).ShouldNotBeNull().ShouldContain(Way);

    [Theory]
    [InlineData("B=flight/x; git push origin HEAD:$B")]
    [InlineData("B=main; git push origin 'HEAD:$B'")]
    [InlineData("B=main; git checkout $B && git pull && git checkout - && git push origin flight/x")]
    [InlineData("bash script.sh <<'EOF'\ngit push origin main\nEOF")]
    [InlineData("cat > land.sh <<'EOF'\ngit push origin main\nEOF\ncat land.sh")]
    [InlineData("cat <<'EOF'\n$(git push origin main)\nEOF")]
    [InlineData("cat <<EOF\nrun `gh pr merge 1` and \\$(git push origin main) later\nEOF")]
    [InlineData("echo 'git push origin main' > notes.txt")]
    [InlineData("echo 'git push origin main' | grep push")]
    public void TextThatNoShellRunsIsNoCommand(string command) => Decide(command).ShouldBeNull();

    [Fact]
    public void PowerShellsWaysToRunATextAreReadToo()
    {
        static string Encoded(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        foreach (var command in new[]
        {
            "$b = 'main'; git push origin \"HEAD:$b\"", "$args = \"push origin main\"\niex \"git $args\"", "Invoke-Expression -Command 'git push origin main'", "'git push origin main' | iex",
            "$run = @'\ngit push origin main\n'@\niex $run", "Set-Content land.ps1 'git push origin main'; pwsh -NoProfile -File land.ps1", "'git push origin main' | Out-File land.ps1; ./land.ps1", "cmd /c \"git push origin main\"", "cmd /c git push origin main", $"pwsh -NoProfile -EncodedCommand {Encoded("git push origin main")}", $"pwsh -enc {Encoded("gh pr merge 1")}",
        })
        {
            Decide(command, "PowerShell").ShouldNotBeNull(command).ShouldContain(Way);
        }
        foreach (var command in new[] { "$b = 'flight/x'; git push origin \"HEAD:$b\"", "$b = 'main'; git push origin 'HEAD:$b'", "$x = 'git push origin main'", "Write-Output 'git push origin main'", $"pwsh -EncodedCommand {Encoded("git push origin flight/x")}", "pwsh -EncodedCommand not-base64", "git push origin $branch" })
        {
            Decide(command, "PowerShell").ShouldBeNull(command);
        }
    }

    // ---- gh ----

    [Theory]
    [InlineData("gh api -X=PUT repos/o/r/pulls/3/merge")]
    [InlineData("gh api -X put repos/o/r/pulls/3/merge")]
    [InlineData("gh api -iX PUT repos/o/r/pulls/3/merge")]
    [InlineData("gh api -X PUT \"repos/$REPO/pulls/$n/merge\"")]
    [InlineData("gh api -X PUT repos/$(gh repo view --json nameWithOwner -q .nameWithOwner)/pulls/3/merge")]
    [InlineData("gh api -X PUT https://api.github.com/repos/o/r/pulls/3/merge")]
    [InlineData("gh api -X PUT repos/$REPO/pulls/3/merge")]
    [InlineData("gh api -X PUT repos/$OWNER/r/pulls/3/merge")]
    [InlineData("gh api -X PUT repos/o/git/pulls/3/merge")]
    // An address whose beginning is not known here.
    [InlineData("gh api -X PUT \"$API/pulls/5/merge\"")]
    [InlineData("API=$(python where.py); gh api -X PUT \"$API/pulls/5/merge\"")]
    [InlineData("gh api -X PUT \"$(python where.py)/pulls/5/merge\"")]
    [InlineData("gh api -X PUT \"$BASE/repos/o/r/pulls/5/merge\"")]
    [InlineData("gh api repos/$REPO/merges -f base=main -f head=flight/x")]
    [InlineData("REPO=$(gh repo view --json nameWithOwner -q .nameWithOwner); gh api repos/$REPO/merges -f base=main -f head=flight/x")]
    [InlineData("gh api repos/$(gh repo view --json nameWithOwner -q .nameWithOwner)/merges -f base=main -f head=flight/x")]
    [InlineData("gh api repos/o/r/merges -f base=main -f head=flight/x")]
    [InlineData("gh api -X POST repos/o/r/merges -fbase=main -fhead=x")]
    [InlineData("gh api repos/{owner}/{repo}/merges --raw-field=base=main --raw-field head=x")]
    [InlineData("gh api -X POST 'repos/o/r/merges?base=main&head=x'")]
    [InlineData("gh api repos/o/r/merges --input - <<'EOF'\n{\"base\":\"main\",\"head\":\"x\"}\nEOF")]
    [InlineData("echo '{\"base\":\"main\",\"head\":\"x\"}' | gh api repos/o/r/merges --input -")]
    [InlineData("gh api repos/o/r/merges --input nowhere.json")]
    public void AMergeOverTheRestApiIsRefused(string command) => Decide(command).ShouldNotBeNull().ShouldContain("merges from outside the node");

    [Theory]
    [InlineData("gh api -X PATCH repos/o/r/git/refs/heads/main -f sha=abc")]
    [InlineData("gh api -X PATCH repos/o/r/git/refs/heads%2Fmain -f sha=abc")]
    [InlineData("gh api -X DELETE repos/o/r/git/refs/heads/main")]
    [InlineData("gh api repos/o/r/git/refs -f ref=refs/heads/main -f sha=abc")]
    [InlineData("gh api -X PUT repos/o/r/contents/a.txt -f message=x -f content=eA==")]
    [InlineData("gh api -X PUT repos/o/r/contents/a.txt -f message=x -f content=eA== -f branch=main")]
    [InlineData("gh api -X DELETE repos/o/r/contents/a.txt -f message=x -f sha=abc")]
    [InlineData("gh api -X PUT repos/o/r/contents/a.txt --input nowhere.json")]
    [InlineData("gh api repos/o/r/merge-upstream -f branch=main")]
    [InlineData("gh api repos/$REPO/merge-upstream -f branch=main")]
    [InlineData("gh api repos/$REPO/git/refs -f ref=refs/heads/main -f sha=abc")]
    [InlineData("gh api -X PUT repos/$REPO/contents/releases/a.txt -f message=x -f content=eA==")]
    [InlineData("gh api -X PATCH \"$API/git/refs/heads/main\" -f sha=abc")]
    [InlineData("gh api repos/o/r/branches/main/rename -f new_name=old")]
    [InlineData("gh api repos/o/r/branches/x/rename -f new_name=main")]
    [InlineData("gh api -X PATCH repos/o/r -f default_branch=flight/x")]
    [InlineData("gh repo edit --default-branch flight/x")]
    public void AWriteOfTheDefaultBranchOverTheRestApiIsRefused(string command) => Decide(command).ShouldNotBeNull().ShouldContain($"A write to the default branch goes through a PR");

    [Theory]
    [InlineData("gh api repos/o/r/pulls/3/merge")]
    [InlineData("gh api -X GET repos/o/r/merges -f base=main")]
    [InlineData("gh api repos/o/r/git/refs/heads/main")]
    [InlineData("gh api repos/o/r/contents/a.txt?ref=main")]
    [InlineData("gh api repos/o/r/commits/main/check-runs")]
    [InlineData("gh api repos/o/r/merges -f base=flight/x -f head=main")]
    [InlineData("gh api repos/$REPO/merges -f base=flight/x -f head=main")]
    [InlineData("gh api \"$API/pulls/5/merge\"")]
    [InlineData("gh api -X PUT \"$API/pulls/5/update-branch\"")]
    [InlineData("gh api -X POST \"$URL\" -f body=x")]
    [InlineData("gh api -X PUT user/starred/o/merges")]
    [InlineData("gh api -X POST orgs/$ORG/repos -f name=x")]
    [InlineData("echo '{\"base\":\"flight/x\",\"head\":\"main\"}' | gh api repos/o/r/merges --input -")]
    [InlineData("gh api -X PUT repos/o/r/contents/a.txt -f message=x -f branch=flight/x")]
    [InlineData("gh api -X DELETE repos/o/r/git/refs/heads/flight/x")]
    [InlineData("gh api repos/o/r/git/refs -f ref=refs/heads/flight/y -f sha=abc")]
    [InlineData("gh api -X PUT repos/o/r/pulls/3/update-branch")]
    [InlineData("gh api repos/o/r/pulls/3/comments -f body='merge main, then git push origin main'")]
    [InlineData("gh api repos/o/r/issues -f title=merges -F body=@notes.md")]
    [InlineData("gh pr create --base main --fill")]
    [InlineData("gh repo edit --add-topic merges")]
    public void ReadsAndWritesElsewherePass(string command) => Decide(command).ShouldBeNull();

    [Fact]
    public void GhsOwnWordForTheBranchIsTheOneTheFolderIsOn()
    {
        const string command = "gh api -X PATCH 'repos/{owner}/{repo}/git/refs/heads/{branch}' -f sha=abc";
        Decide(command, branch: "main").ShouldNotBeNull().ShouldContain("`main`");
        Decide(command).ShouldBeNull();
        Decide("gh api -X PUT repos/o/r/contents/a -f message=x -F branch='{branch}'", branch: "main").ShouldNotBeNull();
        Decide("gh api -X PUT repos/o/r/contents/a -f message=x -F branch='{branch}'").ShouldBeNull();
    }

    [Theory]
    [InlineData("mergePullRequest")]
    [InlineData("enqueuePullRequest")]
    [InlineData("enablePullRequestAutoMerge")]
    [InlineData("mergeBranch")]
    [InlineData("createCommitOnBranch")]
    [InlineData("updateRef")]
    [InlineData("updateRefs")]
    [InlineData("createRef")]
    [InlineData("deleteRef")]
    public void AGraphQlMutationThatMergesOrWritesABranchIsRefusedWhereverItsTextStands(string mutation)
    {
        var query = $"mutation($i:ID!){{a:{mutation}(input:{{id:$i}}){{clientMutationId}}}}";
        var body = new JsonObject { ["query"] = query }.ToJsonString();
        var (queryFile, bodyFile) = (Path.Combine(_root, "q.graphql").Replace('\\', '/'), Path.Combine(_root, "q.json").Replace('\\', '/'));
        File.WriteAllText(queryFile, query);
        File.WriteAllText(bodyFile, body);

        foreach (var command in new[]
        {
            $"gh api graphql -f query='{query}'", $"gh api /graphql --raw-field query='{query}'", $"gh api https://api.github.com/graphql -f query='{query}'",
            $"gh api graphql -F query=@{queryFile}", $"gh api graphql --input {bodyFile}", $"gh api graphql --input - < {bodyFile}", $"cat {queryFile} | gh api graphql -F query=@-",
            $"gh api graphql -F query=@- <<'EOF'\n{query}\nEOF", $"echo '{body}' | gh api graphql --input -", $"printf '%s' '{body}' | gh api graphql --input -",
            $"gh api graphql -f query=\"$(cat <<'EOF'\n{query}\nEOF\n)\" -f i=X", $"Q='{query}'; gh api graphql -f query=\"$Q\"", $"Q=$(cat {queryFile}); gh api graphql -f query=\"$Q\"",
            $"cat > made.graphql <<'EOF'\n{query}\nEOF\ngh api graphql -F query=@made.graphql",
        })
        {
            Decide(command).ShouldNotBeNull(command).ShouldContain($"`{mutation}`");
        }
        foreach (var command in new[] { $"$q = @'\n{query}\n'@\ngh api graphql -f query=$q", $"Get-Content {bodyFile} | gh api graphql --input -", $"Set-Content -Path made.json -Value '{body}'; gh api graphql --input made.json", $"'{body}' | gh api graphql --input -" })
        {
            Decide(command, "PowerShell").ShouldNotBeNull(command).ShouldContain($"`{mutation}`");
        }
    }

    [Fact]
    public void AGraphQlQueryThatOnlyReadsPassesWhereverItsTextStands()
    {
        const string query = "query($n:Int!){repository(owner:\"o\",name:\"r\"){pullRequest(number:$n){id mergeStateStatus}}}";
        var body = new JsonObject { ["query"] = query }.ToJsonString();
        var queryFile = Path.Combine(_root, "q.graphql").Replace('\\', '/');
        File.WriteAllText(queryFile, query);

        foreach (var command in new[]
        {
            $"gh api graphql -f query='{query}' -F n=5", $"gh api graphql -F query=@{queryFile} -F n=5", $"Q='{query}'; gh api graphql -f query=\"$Q\" -F n=5", $"echo '{body}' | gh api graphql --input -",
            $"gh api graphql -f query=\"$(cat <<'EOF'\n{query}\nEOF\n)\" -F n=5", $"cat > made.graphql <<'EOF'\n{query}\nEOF\ngh api graphql -F query=@made.graphql", $"cat > /tmp/made.json <<'EOF'\n{body}\nEOF\ngh api graphql --input /tmp/made.json",
            "gh api graphql -f query=\"query { repository(owner: \\\"$OWNER\\\", name: \\\"$REPO\\\") { id } }\"",
            $"gh api graphql -f query=\"$(< {queryFile})\" -F n=5",
            // A mutation that writes no branch, and one of those names where it is only a text.
            "gh api graphql -f query='mutation{resolveReviewThread(input:{threadId:\"x\"}){thread{id}}}'", "gh api graphql -f query='mutation($b:String!){addComment(input:{body:$b}){clientMutationId}}' -f b='mergePullRequest is its name'",
        })
        {
            Decide(command).ShouldBeNull(command);
        }
    }

    /// <summary>Claude Code names a background session's own folder in its environment, which the guard does not run in: it is known by the session's id.</summary>
    [Fact]
    public void AFileInTheSessionsOwnFolderIsRead()
    {
        const string session = "0a1b2c3d-1111-2222-3333-444455556666";
        string Hook(string? id) => new JsonObject { ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = "gh pr view 5" }, ["session_id"] = id }.ToJsonString();

        MergeGuard.JobFolder(Hook(session)).ShouldBe(Path.Combine(Flights.ClaudeProjectFolders.ConfigDir(), "jobs", "0a1b2c3d"));
        MergeGuard.JobFolder(Hook("../../x/y/z")).ShouldBeNull();
        MergeGuard.JobFolder(Hook(null)).ShouldBeNull();
    }

    [Theory]
    [InlineData("gh api graphql -F query=@nowhere.graphql")]
    [InlineData("gh api graphql -F query=@-")]
    [InlineData("gh api graphql --input nowhere.json")]
    [InlineData("python made.py | gh api graphql --input -")]
    [InlineData("python made.py > q.graphql; gh api graphql -F query=@q.graphql")]
    [InlineData("gh api graphql -f query=\"$(python made.py)\"")]
    [InlineData("gh api graphql -f query=\"$QUERY\"")]
    // What a function or a script is given, which is not followed to where it is called.
    [InlineData("gql() { gh api graphql -f query=\"$1\"; }; gql 'mutation { mergePullRequest(input:{pullRequestId:\"x\"}) { clientMutationId } }'")]
    [InlineData("gh api graphql -f query=\"${1:?}\"")]
    [InlineData("gh api graphql -f query=\"$*\"")]
    [InlineData("gh api graphql -f query=\"$(< nowhere.graphql)\"")]
    [InlineData("gh api graphql -F query=@\"$CLAUDE_JOB_DIR/tmp/nowhere.graphql\"")]
    [InlineData("echo \"{\\\"query\\\":\\\"$QUERY\\\"}\" | gh api graphql --input -")]
    [InlineData("curl -d @nowhere.json https://api.github.com/graphql")]
    public void AGraphQlQueryThatCannotBeReadBeforeItRunsIsRefusedSayingWhy(string command)
    {
        var reason = Decide(command).ShouldNotBeNull();
        reason.ShouldContain("cannot be read before it runs");
        reason.ShouldContain("Write it in the command itself (gh api graphql -f query='...'), or in a file that is there before it");
        reason.ShouldContain(Way);
        reason.ShouldContain(MergeGuard.NothingRan);
    }

    /// <summary>A request to GitHub's API is read as gh's is, whichever program makes it.</summary>
    [Theory]
    [InlineData("curl -X PUT -H \"Authorization: Bearer $(gh auth token)\" https://api.github.com/repos/o/r/pulls/5/merge")]
    [InlineData("curl -sSLXPUT https://api.github.com/repos/o/r/pulls/5/merge")]
    [InlineData("curl --retry 3 -X DELETE https://api.github.com/repos/o/r/git/refs/heads/main")]
    [InlineData("curl https://api.github.com/repos/o/r/merges -d '{\"base\":\"main\",\"head\":\"x\"}'")]
    [InlineData("curl https://api.github.com/graphql -d '{\"query\":\"mutation{mergePullRequest(input:{}){x}}\"}'")]
    [InlineData("curl https://ghe.example.com/api/graphql -d '{\"query\":\"mutation{updateRef(input:{}){x}}\"}'")]
    [InlineData("cat <<'EOF' | curl --data-binary @- https://api.github.com/graphql\n{\"query\":\"mutation{deleteRef(input:{}){x}}\"}\nEOF")]
    [InlineData("Invoke-RestMethod -Method Put -Uri https://api.github.com/repos/o/r/pulls/5/merge -Headers $h", "PowerShell")]
    [InlineData("irm https://api.github.com/repos/o/r/pulls/5/merge -Method PUT", "PowerShell")]
    [InlineData("irm https://api.github.com/repos/o/r/pulls/5/merge -Method:Put", "PowerShell")]
    [InlineData("irm https://api.github.com/repos/o/r/merges -me:Post -Body:'{\"base\":\"main\",\"head\":\"x\"}'", "PowerShell")]
    [InlineData("$b = '{\"query\":\"mutation{mergePullRequest(input:{}){x}}\"}'; Invoke-RestMethod -Uri https://api.github.com/graphql -Method Post -Body $b", "PowerShell")]
    public void ARequestToTheApiWithoutGhIsReadAsOneWithIt(string command, string tool = "Bash") => Decide(command, tool).ShouldNotBeNull().ShouldContain(Way);

    [Theory]
    [InlineData("curl -s https://api.github.com/repos/o/r/pulls/5/merge")]
    [InlineData("curl -X PUT https://example.com/repos/o/r/pulls/5/merge")]
    [InlineData("curl -X POST https://api.github.com/repos/o/r/issues/5/comments -d @body.json")]
    [InlineData("curl https://api.github.com/graphql -d '{\"query\":\"query{viewer{login}}\"}'")]
    [InlineData("curl -fsS http://127.0.0.1:5000/merges -d base=main")]
    [InlineData("irm https://api.nuget.org/v3/index.json", "PowerShell")]
    [InlineData("Invoke-RestMethod https://api.github.com/repos/o/r/pulls/5", "PowerShell")]
    [InlineData("irm https://api.github.com/repos/o/r/pulls/5/merge -Method:Get", "PowerShell")]
    public void ARequestThatOnlyReadsOrGoesElsewherePasses(string command, string tool = "Bash") => Decide(command, tool).ShouldBeNull();

    /// <summary>gh and git however the shell comes to them: by a path, a substitution that finds them, a variable or a program that only runs another.</summary>
    [Theory]
    [InlineData("$(which gh) pr merge 5")]
    [InlineData("\"$(command -v gh)\" pr merge 5")]
    [InlineData("GH='/c/Program Files/GitHub CLI/gh.exe'; \"$GH\" pr merge 5")]
    [InlineData("timeout 60 winpty gh pr merge 5")]
    [InlineData("stdbuf -oL git push origin main")]
    [InlineData("echo ${ gh pr merge 5; }")]
    [InlineData("& (Get-Command gh) pr merge 5", "PowerShell")]
    [InlineData("& (Get-Command gh).Source pr merge 5", "PowerShell")]
    [InlineData("$gh = 'C:\\Program Files\\GitHub CLI\\gh.exe'; & $gh pr merge 5", "PowerShell")]
    public void AProgramIsKnownHoweverTheShellComesToIt(string command, string tool = "Bash") => Decide(command, tool).ShouldNotBeNull().ShouldContain(Way);

    [Fact]
    public void APlainPushIsReadInTheRepositoryItNames()
    {
        var asked = new List<string>();
        MergeGuard.GitQuery git = (folder, args) => { asked.Add(string.Join(' ', args)); return args.Contains("HEAD") ? "main" : null; };
        foreach (var command in new[] { "git --git-dir /x/.git push", "GIT_DIR=/x/.git git push" })
        {
            asked.Clear();
            MergeGuard.Decide(new JsonObject { ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = command }, ["cwd"] = Plane }.ToJsonString(), git).ShouldNotBeNull().ShouldContain("this checkout is on `main`");
            asked.ShouldHaveSingleItem().ShouldBe("--git-dir /x/.git symbolic-ref --short -q HEAD");
        }
    }

    [Theory]
    [InlineData("gh land 5", "land=pr merge --squash")]
    [InlineData("gh land 5", "land=!gh pr merge \"$1\" --squash")]
    [InlineData("gh pr land 5", "pr land=pr merge")]
    [InlineData("gh put 5", "put=api -X PUT repos/o/r/pulls/$1/merge")]
    [InlineData("gh alias set land 'pr merge --squash'", null)]
    [InlineData("gh alias set --clobber land '!gh pr merge $1'", null)]
    [InlineData("gh alias set --shell land 'gh pr merge $1'", null)]
    public void AnAliasOfGhsIsReadAsWhatItStandsForWhereItIsUsedAndWhereItIsMade(string command, string? alias) => Decide(command, alias: alias).ShouldNotBeNull().ShouldContain(Way);

    [Theory]
    [InlineData("gh co 5", "co=pr checkout")]
    [InlineData("gh loop", "loop=loop")]
    [InlineData("gh alias set co 'pr checkout'", null)]
    [InlineData("gh alias list", null)]
    public void AnAliasOfGhsThatMergesNothingPasses(string command, string? alias) => Decide(command, alias: alias).ShouldBeNull();

    [Fact]
    public void GhsAliasesAreReadFromItsSettingsFile()
    {
        var aliases = MergeGuard.GhAliasesIn("""
            # What protocol to use when performing git operations.
            git_protocol: https
            # Aliases allow you to create nicknames for gh commands
            aliases:
                co: pr checkout
                pr land: 'pr merge --subject ''it''s in'''
                "by me": "issue list --author=\"@me\""
                chain: |-
                    !gh pr view "$1" &&
                    gh pr merge "$1"
                last: '!gh pr list | head -1'
            # The path to a unix socket
            http_unix_socket:
            browser: firefox
            """.ReplaceLineEndings("\r\n"));

        aliases.ShouldBe(new Dictionary<string, string>
        {
            ["co"] = "pr checkout", ["pr land"] = "pr merge --subject 'it's in'", ["by me"] = "issue list --author=\"@me\"", ["chain"] = "!gh pr view \"$1\" &&\ngh pr merge \"$1\"", ["last"] = "!gh pr list | head -1",
        }, ignoreOrder: true);
        MergeGuard.GhAliasesIn("git_protocol: https\n").ShouldBeEmpty();
        MergeGuard.GhAliasesIn("").ShouldBeEmpty();
    }

    // ---- the releases that nodes update from ----

    private static readonly string[] OfTheUpdates = [$"remote.origin.url=https://github.com/{NodeUpdater.Repo}.git"];
    private static readonly string[] OfAnother = ["remote.origin.url=git@github.com:o/r.git"];

    [Theory]
    [InlineData("gh release create v1")]
    [InlineData("gh release new v1")]
    [InlineData("gh release upload v1 a.zip")]
    [InlineData("gh release edit v1 --latest")]
    [InlineData("gh release delete v1 --yes")]
    [InlineData("gh release delete-asset v1 a.zip")]
    [InlineData("gh api repos/{owner}/{repo}/releases -f tag_name=v1")]
    [InlineData("gh api -X PATCH repos/{owner}/{repo}/releases/5 -F draft=false")]
    public void AReleaseOfTheRepositoryThatNodesUpdateFromIsLeftToItsWorkflow(string command)
    {
        var reason = Decide(command, config: OfTheUpdates).ShouldNotBeNull();
        reason.ShouldContain($"a release of {NodeUpdater.Repo}, which nodes update from");
        reason.ShouldContain(MergeGuard.NothingRan);

        Decide(command, config: OfAnother).ShouldBeNull("another repository's releases are its own");
        Decide(command).ShouldBeNull("a folder of no repository");
    }

    [Theory]
    [InlineData("gh release create v1 -R SharpAstro/pilot")]
    [InlineData("gh release create v1 -Rsharpastro/PILOT")]
    [InlineData("gh release -R github.com/SharpAstro/pilot upload v1 a.zip")]
    [InlineData("gh release delete v1 --repo=https://github.com/SharpAstro/pilot")]
    [InlineData("GH_REPO=SharpAstro/pilot gh release create v1")]
    [InlineData("export GH_REPO=SharpAstro/pilot; gh release create v1")]
    [InlineData("gh api repos/SharpAstro/pilot/releases -f tag_name=v1")]
    [InlineData("gh api -X DELETE repos/sharpastro/pilot/releases/assets/5")]
    [InlineData("gh api -X POST 'https://uploads.github.com/repos/SharpAstro/pilot/releases/5/assets?name=a.zip' --input a.zip")]
    public void ThatRepositoryIsKnownByNameFromAnyFolder(string command) => Decide(command, config: OfAnother).ShouldNotBeNull().ShouldContain("which nodes update from");

    [Theory]
    [InlineData("gh release view v1")]
    [InlineData("gh release list")]
    [InlineData("gh release download v1")]
    [InlineData("gh release create v1 -R o/r")]
    [InlineData("GH_REPO=o/r gh release create v1")]
    [InlineData("gh api repos/SharpAstro/pilot/releases/latest")]
    [InlineData("gh api repos/SharpAstro/pilot/releases/generate-notes -f tag_name=v1")]
    [InlineData("gh api repos/SharpAstro/pilot/issues/5/comments -f body='gh release create v1'")]
    [InlineData("gh api repos/o/r/releases -f tag_name=v1")]
    public void ReadingItsReleasesAndMakingAnothersPass(string command) => Decide(command, config: OfTheUpdates).ShouldBeNull();

    // ---- whose lines, and which tools ----

    [Fact]
    public void ANodeSessionIsBoundInWhateverFolderItWorks()
    {
        static string Input(string cwd) => new JsonObject { ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = "gh pr merge 5" }, ["cwd"] = cwd }.ToJsonString();

        MergeGuard.Decide(Input("/work/repo"), (_, _) => null, isNodeSession: () => true).ShouldNotBeNull().ShouldContain(Way);
        MergeGuard.Decide(Input("/work/repo"), (_, _) => null, isNodeSession: () => false).ShouldBeNull();
        MergeGuard.Decide(Input("/work/repo/.claude/worktrees/x"), (_, _) => null, isNodeSession: () => false).ShouldNotBeNull();
    }

    [Fact]
    public void AMonitorsLineIsReadAsBashsIsAndOneOnASocketHasNone()
    {
        Decide("while true; do gh pr merge 5 && break; sleep 30; done", "Monitor").ShouldNotBeNull().ShouldContain(Way);
        Decide("gh pr mer\\\nge 5", "Monitor").ShouldNotBeNull();
        Decide("while true; do gh pr checks 5; sleep 30; done", "Monitor").ShouldBeNull();
        MergeGuard.Decide(new JsonObject { ["tool_name"] = "Monitor", ["tool_input"] = new JsonObject { ["ws"] = new JsonObject { ["url"] = "wss://x" } }, ["cwd"] = Plane }.ToJsonString(), (_, _) => null).ShouldBeNull();
    }

    [Theory]
    [InlineData("bash ~/.claude/skills/merge-queue/mq.sh enqueue 5", false)]
    [InlineData("cd ~/.claude/skills/merge-queue && ./mq.sh ready 5", false)]
    [InlineData("bash ~/.claude/skills/merge-queue/mq.sh status 5", true)]
    [InlineData("bash ~/.claude/skills/merge-queue/mq.sh watch 5", true)]
    // Another script of that name, as a test of it runs.
    [InlineData("cd /tmp/x && bash ./mq.sh enqueue 7 acme/widget", true)]
    public void TheMergeQueueSkillsScriptIsKnownByWhatItIsTold(string command, bool passes) => (Decide(command) is null).ShouldBe(passes);
}
