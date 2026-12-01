internal static class PreviewTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public static async Task Run(DemoFiles files, string root)
    {
        var clock = new Clock();
        var previews = new EditPreviews(files, clock);
        await files.Create("preview.md", "old\n");
        var preview = await previews.Propose("preview.md", "old\n", "new\n");
        if (!preview.Diff.Contains("-old\n+new\n") || preview.OriginalHash == preview.ProposedHash ||
            await files.Read("preview.md") != "old\n" || (await previews.Get(preview.Id)).FileChanged)
            throw new Exception("Invalid preview or file modified.");
        await Reject(() => previews.Propose("preview.md", "stale", "new"));
        await Reject(() => previews.Propose("preview.md", "old\n", "old\n"));
        await Reject(() => previews.Propose("preview.md", "old\n", new string('x', DemoFiles.MaxBytes + 1)));
        await Reject(() => previews.Propose("../preview.md", "old\n", "new"));
        var noNewline = await previews.Propose("preview.md", "old\n", "new");
        if (!noNewline.Diff.Contains("\\ No newline at end of file")) throw new Exception("Missing newline marker.");
        await File.WriteAllTextAsync(Path.Combine(root, "preview.md"), "changed externally");
        if (!(await previews.Get(preview.Id)).FileChanged) throw new Exception("Stale file not detected.");
        clock.Now = clock.Now.AddMinutes(11);
        await Reject(() => previews.Get(preview.Id));
        await Reject(() => new EditPreviews(files).Get(noNewline.Id));
        for (var i = 0; i < 20; i++) await previews.Propose("preview.md", "changed externally", "next " + i);
        await Reject(() => previews.Propose("preview.md", "changed externally", "over capacity"));
        Console.WriteLine("PASS: preview diff, no mutation, stale input/file, expiry/restart, capacity and limits.");
    }
    private static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (ArgumentException) { return; }
        throw new Exception("Invalid preview was accepted.");
    }
}
