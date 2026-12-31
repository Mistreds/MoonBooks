using System.IO.Compression;
using System.Text;

namespace MoonBooks.Tests;

internal static class EpubSamples
{
    public static string WriteSampleEpub(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var mime = archive.CreateEntry("mimetype", CompressionLevel.NoCompression);
        using (var writer = new StreamWriter(mime.Open(), new UTF8Encoding(false)))
            writer.Write("application/epub+zip");

        Write(archive, "META-INF/container.xml", """
            <?xml version="1.0"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);
        Write(archive, "OEBPS/content.opf", """
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uid">id-1</dc:identifier>
                <dc:title>Epub Tale</dc:title>
                <dc:creator>Ann Writer</dc:creator>
                <dc:language>en</dc:language>
                <dc:subject>fantasy, space</dc:subject>
                <dc:description>An annotation.</dc:description>
                <meta name="calibre:series" content="Orbit"/>
              </metadata>
              <manifest>
                <item id="chap" href="chapter1.xhtml" media-type="application/xhtml+xml"/>
                <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
              </manifest>
              <spine>
                <itemref idref="chap"/>
              </spine>
            </package>
            """);
        Write(archive, "OEBPS/chapter1.xhtml", """
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops">
              <head><title>Chapter One</title></head>
              <body>
                <h1>Chapter One</h1>
                <p>Hello paragraph.</p>
                <p>See <a epub:type="noteref" href="#fn1">1</a>.</p>
                <aside id="fn1" epub:type="footnote"><p>A note.</p></aside>
              </body>
            </html>
            """);
        Write(archive, "OEBPS/nav.xhtml", """
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops">
              <body>
                <nav epub:type="toc"><ol><li><a href="chapter1.xhtml">Chapter One</a></li></ol></nav>
              </body>
            </html>
            """);
        return path;
    }

    public static string WriteBrokenTitleEpub(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var mime = archive.CreateEntry("mimetype", CompressionLevel.NoCompression);
        using (var writer = new StreamWriter(mime.Open(), new UTF8Encoding(false)))
            writer.Write("application/epub+zip");
        Write(archive, "META-INF/container.xml", """
            <?xml version="1.0"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);
        Write(archive, "OEBPS/content.opf", """
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="2.0" unique-identifier="uid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uid">id-2</dc:identifier>
                <dc:title>Битва</dc:title>
                <dc:creator>Автор</dc:creator>
                <dc:language>ru</dc:language>
                <meta name="cover" content="cover-id"/>
              </metadata>
              <manifest>
                <item id="chap" href="chapter1.xhtml" media-type="application/xhtml+xml"/>
                <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
                <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>
                <item id="cover-id" href="images/cover.jpg" media-type="image/png"/>
              </manifest>
              <spine toc="ncx">
                <itemref idref="chap"/>
              </spine>
            </package>
            """);
        Write(archive, "OEBPS/chapter1.xhtml", """
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml">
              <head><title/></head>
              <body>
                <div class="title1"><p class="p">Пролог</p></div>
                <p class="empty-line"/>
                <p class="p1">Текст главы.</p>
                <svg xmlns="http://www.w3.org/2000/svg">
                  <image xlink:href="images/cover.jpg" xmlns:xlink="http://www.w3.org/1999/xlink"/>
                </svg>
              </body>
            </html>
            """);
        Write(archive, "OEBPS/nav.xhtml", """
            <?xml version="1.0" encoding="utf-8"?>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops">
              <body>
                <nav epub:type="toc"><ol><li><a href="chapter1.xhtml">Пролог</a></li></ol></nav>
              </body>
            </html>
            """);
        Write(archive, "OEBPS/toc.ncx", """
            <?xml version="1.0" encoding="utf-8"?>
            <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
              <head><meta name="dtb:uid" content="id-2"/></head>
              <docTitle><text>Битва</text></docTitle>
              <navMap>
                <navPoint id="n1" playOrder="1">
                  <navLabel><text>Пролог</text></navLabel>
                  <content src="chapter1.xhtml"/>
                </navPoint>
              </navMap>
            </ncx>
            """);
        var image = archive.CreateEntry("OEBPS/images/cover.jpg");
        using var imageStream = image.Open();
        imageStream.Write(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        return path;
    }

    private static void Write(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
