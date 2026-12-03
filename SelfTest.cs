internal static class SelfTest
{
    public static async Task Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "desktop-mcp-test-" + Guid.NewGuid().ToString("N"));
        var files = new DemoFiles(root, Path.Combine(root,".test-store"));
        try
        {
            var profile = Path.Combine(root, ".test-profile");
            var legacy = Path.Combine(profile, "KyoPrep", "DesktopFilesystemMcp", ".sets", "workspace");
            var expected = Path.Combine(profile, "DesktopFilesystemMcp", ".sets", "workspace");
            Directory.CreateDirectory(legacy);
            File.WriteAllText(Path.Combine(legacy, "record.json"), "{}");
            if (DemoFiles.ResolveChangeSetStore(profile, "workspace") != expected || Directory.Exists(legacy) ||
                File.ReadAllText(Path.Combine(expected, "record.json")) != "{}" ||
                DemoFiles.ResolveChangeSetStore(profile, "workspace") != expected)
                throw new Exception("Change-set store migration or reopen failed.");
            Directory.CreateDirectory(legacy);
            try
            {
                DemoFiles.ResolveChangeSetStore(profile, "workspace");
                throw new Exception("Conflicting change-set stores were accepted.");
            }
            catch (IOException) when (Directory.Exists(legacy) && Directory.Exists(expected)) { }

            await files.Create("hello.txt", "Fictional demo data");
            if (await files.Read("hello.txt") != "Fictional demo data" || !files.List().SequenceEqual(new[] { "hello.txt" }))
                throw new Exception("Round trip failed.");
            await Reject(() => files.Create("hello.txt", "overwrite"));
            foreach (var name in new[] { "../escape.txt", "C:\\escape.txt", "sub/../../escape.rs", "target/generated.rs", ".git/config.cs", "src/NUL.rs", "hello.txt:stream", "CON.txt", "app.exe", "..", "a.txt." })
                await Reject(() => files.Create(name, "blocked"));
            await Reject(() => files.Create("large.txt", new string('x', DemoFiles.MaxBytes + 1)));
            await File.WriteAllTextAsync(Path.Combine(root, "large.txt"), new string('x', DemoFiles.MaxBytes + 1));
            await Reject(() => files.Read("large.txt"));
            await File.WriteAllBytesAsync(Path.Combine(root, "invalid.txt"), new byte[] { 0xff, 0xfe });
            await Reject(() => files.Read("invalid.txt"));
            foreach (var name in new[] { "rust/src/lib.rs", "rust/Cargo.toml", "dotnet/App/Hello.cs", "dotnet/App/App.csproj" })
            {
                await files.Create(name, "original");
                var proposals = new EditPreviews(files);
                var proposal = await proposals.Target(name, EditPreviews.Hash("original"), "original", "updated");
                proposals.Apply(proposal.Id);
                if (await files.Read(name) != "updated" || !files.List().Contains(name))
                    throw new Exception("Project edit failed for " + name);
            }
            if (!files.List("rust").SequenceEqual(new[] { "rust/Cargo.toml", "rust/src/lib.rs" }))
                throw new Exception("Project directory listing failed.");
            var longSource = new string('a', 20_000) + "\r\n" + new string('b', 20_000) + "\r\nfn main() {}\n";
            await files.Create("paged.rs", longSource);
            var editor = new EditPreviews(files);
            var tools = new FileTools(files, editor);
            using var first = System.Text.Json.JsonDocument.Parse(await tools.ReadFile("paged.rs"));
            if (first.RootElement.GetProperty("nextLine").GetInt32() != 2)
                throw new Exception("Automatic page exceeded its byte budget.");
            using var last = System.Text.Json.JsonDocument.Parse(await tools.ReadFile("paged.rs", startLine: 3, lineCount: 1));
            var page = last.RootElement;
            if (page.GetProperty("content").GetString() != "fn main() {}\n" || page.GetProperty("nextLine").ValueKind != System.Text.Json.JsonValueKind.Null)
                throw new Exception("Wrong selected line.");
            var targeted = await editor.Target("paged.rs", page.GetProperty("version").GetString()!, "main", "run");
            await File.WriteAllTextAsync(Path.Combine(root, "paged.rs"), "x" + longSource);
            await Reject(() => Task.FromResult(editor.Apply(targeted.Id)));
            var workflowId = Guid.NewGuid().ToString();
            var workflow = await files.StartWorkflow(workflowId,"Implement a CLI flag","cargo-test");
            if (workflow.StepId != "inspect" || files.Next(workflowId).Revision != 0) throw new Exception("Read advanced workflow.");
            files.Complete(workflowId,"inspect",0,"Identified CLI and acceptance test",null);
            var restarted = new DemoFiles(root, Path.Combine(root,".test-store"));
            var resumed = restarted.Complete(workflowId,"inspect",0,"Identified CLI and acceptance test",null);
            if (resumed.StepId != "stage" || resumed.Revision != 1) throw new Exception("Restart/retry lost progress.");
            await Reject(() => Task.FromResult(restarted.Complete(workflowId,"inspect",0,"conflicting outcome",null)));
            var draft = await restarted.Sets.Propose([new FileChange("workflow-test.rs","fn example() {}")]);
            restarted.Complete(workflowId,"stage",1,"Staged CLI",draft.Id);
            await Reject(() => Task.FromResult(restarted.Complete(workflowId,"verify",2,"claimed pass",null)));
            if (new DemoFiles(root, Path.Combine(root,".test-store")).Next(workflowId).StepId != "verify") throw new Exception("Durable proposal missing on restart.");
            Console.WriteLine("PASS: durable workflow resume, retry, conflict and stale proposal handling.");
            var db = Path.Combine(root,".test-store");
            var baseSet = await files.Sets.Propose([new FileChange("hello.txt",OriginalVersion:EditPreviews.Hash("Fictional demo data"),
                Replacements:[new("demo","sample")]),new FileChange("created.rs","// first")]);
            var reopened = new DemoFiles(root,db);
            var revision = await reopened.Sets.Propose([new FileChange("created.rs",OriginalVersion:EditPreviews.Hash("// first"),
                Replacements:[new("first","second")])],baseSet.Id);
            if (revision.Files.Length != 2 || revision.RevisionDiffs?.Length != 1 || reopened.Sets.Get(baseSet.Id).Status != "Superseded")
                throw new Exception("Revision lineage or carry-forward failed.");
            await reopened.Sets.Apply(revision.Id);
            var inverse = await files.Sets.Revert(revision.Id);
            if (!inverse.Files.Any(f=>f.Operation=="Remove") || await files.Read("created.rs")!="// second")
                throw new Exception("Invalid inverse preview.");
            files.Replace("created.rs",EditPreviews.Hash("// second"),"manual");
            await Reject(()=>files.Sets.Apply(inverse.Id));
            if (await files.Read("hello.txt")!="Fictional sample data") throw new Exception("Partial revert before conflict.");
            files.Replace("created.rs",EditPreviews.Hash("manual"),"// second");
            await files.Sets.Apply(inverse.Id);
            if (File.Exists(Path.Combine(root,"created.rs")) || await files.Read("hello.txt")!="Fictional demo data")
                throw new Exception("Inverse did not restore originals.");
            Console.WriteLine("PASS: restart, targeted revision, carry-forward, revert conflict and successful restore.");
            var guarded = new DemoFiles(root, db, requireReview:true);
            var guardedTools = new FileTools(guarded,new EditPreviews(guarded));
            async Task MustRequireReview(Func<Task> call)
            {
                try { await call(); }
                catch (ModelContextProtocol.McpException) { return; }
                throw new Exception("Write bypassed review.");
            }
            await MustRequireReview(()=>guardedTools.CreateFile("gate.cs","new"));
            var edit = await guardedTools.ProposeEdit("hello.txt","Fictional demo data","changed");
            await MustRequireReview(()=>Task.FromResult(guardedTools.ApplyEdit(edit.Id)));
            var set = await guarded.Sets.Propose([new FileChange("gate.cs","first")]);
            await MustRequireReview(()=>guardedTools.ApplyChangeSet(set.Id));
            guarded.Sets.ApproveLocally(set);
            var updated = await guarded.Sets.Propose([new FileChange("gate.cs","second",EditPreviews.Hash("first"))],set.Id);
            await MustRequireReview(()=>guardedTools.ApplyChangeSet(updated.Id));
            guarded.CheckNew("gate.cs");
            new DemoFiles(root,db).Sets.ApproveLocally(updated);
            await guardedTools.ApplyChangeSet(updated.Id);
            if (await guarded.Read("gate.cs")!="second") throw new Exception("Approved revision not applied.");
            var revert = await guarded.Sets.Revert(updated.Id);
            await MustRequireReview(()=>guardedTools.ApplyChangeSet(revert.Id));
            Console.WriteLine("PASS: required review for creates, edits, revisions and reverts; independent operator approval.");
            await PreviewTests.Run(files, root);
            await ProtocolTest.Run(files);
            Console.WriteLine("PASS: file round trip, create-only writes, path/device/stream rejection, byte limits and invalid UTF-8.");
        }
        finally
        {
            // The unique test directory is the only deletion target.
            Directory.Delete(root, true);
        }
    }
    private static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return; }
        throw new Exception("An unsafe operation was accepted.");
    }
}
