using System.Text;
using System.Text.Json;

internal static class LinePage
{
    public static string Render(string text, int start, int count)
    {
        if (start < 1 || count is < 1 or > 500)
            throw new ArgumentException("Use a positive startLine and 1 to 500 lines.");
        int position = 0;
        for (int line = 1; line < start; line++)
        {
            int newline = text.IndexOf('\n', position);
            if (newline < 0) throw new ArgumentException("startLine is past the end of the file.");
            position = newline + 1;
        }
        if (position == text.Length && start != 1)
            throw new ArgumentException("startLine is past the end of the file.");

        int first = position, bytes = 0, lines = 0;
        while (position < text.Length && lines < count)
        {
            int newline = text.IndexOf('\n', position);
            int end = newline < 0 ? text.Length : newline + 1;
            int size = Encoding.UTF8.GetByteCount(text.AsSpan(position, end - position));
            if (bytes + size > DemoFiles.PageBytes)
            {
                if (lines == 0) throw new ArgumentException("This line exceeds the 32 KiB page limit.");
                break;
            }
            bytes += size;
            position = end;
            lines++;
        }
        return JsonSerializer.Serialize(new {
            content = text[first..position], version = EditPreviews.Hash(text),
            startLine = start, lineCount = lines,
            nextLine = position < text.Length ? (int?)(start + lines) : null
        });
    }
}
