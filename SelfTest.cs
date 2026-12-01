internal static class SelfTest
{
    public static async Task Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "desktop-mcp-test-" + Guid.NewGuid().ToString("N"));
        var files = new DemoFiles(root);
        try
        {
            await files.Create("hello.txt", "Fictional demo data");
            if (await files.Read("hello.txt") != "Fictional demo data" || !files.List().SequenceEqual(new[] { "hello.txt" }))
                throw new Exception("Round trip failed.");
            await Reject(() => files.Create("hello.txt", "overwrite"));
            foreach (var name in new[] { "../escape.txt", "C:\\escape.txt", "sub/file.txt", "hello.txt:stream", "CON.txt", "app.exe", "..", "a.txt." })
                await Reject(() => files.Create(name, "blocked"));
            await Reject(() => files.Create("large.txt", new string('x', DemoFiles.MaxBytes + 1)));
            await File.WriteAllTextAsync(Path.Combine(root, "large.txt"), new string('x', DemoFiles.MaxBytes + 1));
            await Reject(() => files.Read("large.txt"));
            await File.WriteAllBytesAsync(Path.Combine(root, "invalid.txt"), new byte[] { 0xff, 0xfe });
            await Reject(() => files.Read("invalid.txt"));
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
