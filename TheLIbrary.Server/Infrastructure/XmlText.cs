using System.Xml;
using System.Xml.Linq;

namespace TheLibrary.Server.Infrastructure;

// OpenLibrary data occasionally carries control characters (prod has titles,
// an author name and ~130 Subjects strings with U+0001..U+001F). Those are
// illegal in XML 1.0, and XDocument.ToString() throws on them — one bad title
// turned a whole OPDS/RSS feed into a 500. Strip them before they reach XML.
public static class XmlText
{
    public static string Clean(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        for (int i = 0; i < s.Length; i++)
        {
            if (!XmlConvert.IsXmlChar(s[i]) && !(char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])))
                return Strip(s);
            if (char.IsHighSurrogate(s[i])) i++;
        }
        return s;
    }

    // Cleans every text node and attribute in a finished tree in place — one
    // choke point instead of wrapping each field that might carry OL data.
    public static XElement CleanTree(XElement root)
    {
        foreach (var text in root.DescendantNodes().OfType<XText>())
            text.Value = Clean(text.Value);
        foreach (var el in root.DescendantsAndSelf())
            foreach (var attr in el.Attributes())
                attr.Value = Clean(attr.Value);
        return root;
    }

    private static string Strip(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb.Append(c).Append(s[i + 1]);
                i++;
            }
            else if (XmlConvert.IsXmlChar(c)) sb.Append(c);
        }
        return sb.ToString();
    }
}
