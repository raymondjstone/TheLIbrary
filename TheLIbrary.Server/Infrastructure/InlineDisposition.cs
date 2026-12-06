using Microsoft.Net.Http.Headers;

namespace TheLibrary.Server.Infrastructure;

// Sets `Content-Disposition: inline` with a filename the browser can use for
// "Save as". Hand-built `filename="…"` headers broke on real library names:
// non-ASCII characters (é, curly quotes) made the server drop the header
// entirely, and an embedded '"' produced a malformed value. This emits an
// ASCII-safe `filename` plus the RFC 5987 `filename*` (UTF-8) form.
public static class InlineDisposition
{
    public static void Set(HttpResponse response, string fileName)
    {
        var ascii = new string(fileName.Select(c => c is >= ' ' and <= '~' && c != '"' && c != '\\' ? c : '_').ToArray());
        var header = new ContentDispositionHeaderValue("inline") { FileName = $"\"{ascii}\"" };
        header.SetHttpFileName(fileName); // adds filename* (UTF-8, percent-encoded)
        header.FileName = $"\"{ascii}\"";  // SetHttpFileName overwrites FileName; keep the safe ASCII form
        response.Headers[HeaderNames.ContentDisposition] = header.ToString();
    }
}
