using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace ZenithApp.Modules.QuickLook;

public sealed record DocxParsedData(
    XDocument DocumentXml,
    XDocument? StylesXml,
    XDocument? NumberingXml,
    Dictionary<string, string> Relationships,
    Dictionary<string, byte[]> MediaBytes);

public sealed record DocxPreviewResult(
    FlowDocument Document,
    int ParagraphCount,
    int WordCount,
    int TableCount,
    int ImageCount);

/// <summary>
/// Парсер и рендерер расширенного предпросмотра DOCX в WPF FlowDocument
/// (поддержка заголовков, стилей текста, цветов, списков, таблиц, гиперссылок и встроенных изображений).
/// </summary>
public static class DocxFlowDocumentRenderer
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";

    public static DocxParsedData ParseArchive(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read);

        var docEntry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("Файл не содержит word/document.xml.");

        XDocument documentXml;
        using (var s = docEntry.Open())
        {
            documentXml = XDocument.Load(s);
        }

        XDocument? stylesXml = TryLoadXml(archive, "word/styles.xml");
        XDocument? numberingXml = TryLoadXml(archive, "word/numbering.xml");
        var relationships = LoadRelationships(archive, "word/_rels/document.xml.rels");
        var mediaBytes = LoadReferencedMedia(archive, relationships);

        return new DocxParsedData(documentXml, stylesXml, numberingXml, relationships, mediaBytes);
    }

    public static DocxPreviewResult BuildFlowDocument(DocxParsedData data)
    {
        var flowDoc = new FlowDocument
        {
            PagePadding = new Thickness(36, 32, 36, 32),
            FontFamily = new FontFamily("Segoe UI, Calibri, Arial"),
            FontSize = 14.5,
            LineHeight = 21.5,
            Foreground = new SolidColorBrush(Color.FromRgb(31, 35, 40)),
            Background = Brushes.White,
            TextAlignment = TextAlignment.Left
        };

        var styles = ParseStyles(data.StylesXml);
        var numberingFormats = ParseNumberingFormats(data.NumberingXml);
        var imagesCache = DecodeImages(data.MediaBytes);

        int paragraphCount = 0;
        int wordCount = 0;
        int tableCount = 0;
        int imageCount = 0;

        var body = data.DocumentXml.Root?.Element(W + "body");
        if (body == null)
        {
            return new DocxPreviewResult(flowDoc, 0, 0, 0, 0);
        }

        List? activeList = null;
        string? activeNumId = null;

        foreach (var element in body.Elements())
        {
            if (element.Name == W + "p")
            {
                var pPr = element.Element(W + "pPr");
                var numPr = pPr?.Element(W + "numPr");
                string? numId = numPr?.Element(W + "numId")?.Attribute(W + "val")?.Value;

                if (!string.IsNullOrEmpty(numId) && numId != "0")
                {
                    if (activeList == null || activeNumId != numId)
                    {
                        activeList = CreateWpfList(numId, numberingFormats);
                        flowDoc.Blocks.Add(activeList);
                        activeNumId = numId;
                    }

                    var para = BuildParagraph(element, styles, data.Relationships, imagesCache, ref wordCount, ref imageCount, isListItem: true);
                    activeList.ListItems.Add(new ListItem(para));
                    paragraphCount++;
                }
                else
                {
                    activeList = null;
                    activeNumId = null;

                    var para = BuildParagraph(element, styles, data.Relationships, imagesCache, ref wordCount, ref imageCount, isListItem: false);
                    flowDoc.Blocks.Add(para);
                    paragraphCount++;
                }
            }
            else if (element.Name == W + "tbl")
            {
                activeList = null;
                activeNumId = null;

                var table = BuildTable(element, styles, data.Relationships, imagesCache, ref wordCount, ref imageCount);
                flowDoc.Blocks.Add(table);
                tableCount++;
            }
        }

        return new DocxPreviewResult(flowDoc, paragraphCount, wordCount, tableCount, imageCount);
    }

    private static XDocument? TryLoadXml(ZipArchive archive, string entryPath)
    {
        var entry = archive.GetEntry(entryPath);
        if (entry == null) return null;
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }

    private static Dictionary<string, string> LoadRelationships(ZipArchive archive, string relsPath)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = archive.GetEntry(relsPath);
        if (entry == null) return result;

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        foreach (var rel in doc.Descendants(RelNs + "Relationship"))
        {
            string? id = rel.Attribute("Id")?.Value;
            string? target = rel.Attribute("Target")?.Value;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
            {
                result[id] = target;
            }
        }
        return result;
    }

    private static Dictionary<string, byte[]> LoadReferencedMedia(ZipArchive archive, Dictionary<string, string> relationships)
    {
        var media = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in relationships.Values)
        {
            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalized = target.TrimStart('/').Replace('\\', '/');
            if (!normalized.StartsWith("word/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "word/" + normalized;
            }

            if (media.ContainsKey(normalized)) continue;

            var entry = archive.GetEntry(normalized);
            if (entry == null || entry.Length > 25 * 1024 * 1024) continue;

            using var stream = entry.Open();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            media[normalized] = ms.ToArray();
        }
        return media;
    }

    private static Dictionary<string, BitmapSource> DecodeImages(Dictionary<string, byte[]> mediaBytes)
    {
        var result = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in mediaBytes)
        {
            try
            {
                using var ms = new MemoryStream(kvp.Value);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                result[kvp.Key] = bmp;
            }
            catch
            {
                // Пропускаем неподдерживаемые форматы (например, WMF/EMF), чтобы не ломать документ
            }
        }
        return result;
    }

    private sealed class StyleInfo
    {
        public string? BasedOn { get; set; }
        public double? FontSize { get; set; }
        public bool? Bold { get; set; }
        public bool? Italic { get; set; }
        public Color? Color { get; set; }
    }

    private static Dictionary<string, StyleInfo> ParseStyles(XDocument? stylesXml)
    {
        var map = new Dictionary<string, StyleInfo>(StringComparer.OrdinalIgnoreCase);
        if (stylesXml?.Root == null) return map;

        foreach (var styleEl in stylesXml.Root.Elements(W + "style"))
        {
            string? id = styleEl.Attribute(W + "styleId")?.Value;
            if (string.IsNullOrEmpty(id)) continue;

            var info = new StyleInfo
            {
                BasedOn = styleEl.Element(W + "basedOn")?.Attribute(W + "val")?.Value
            };

            var rPr = styleEl.Element(W + "rPr");
            if (rPr != null)
            {
                info.Bold = ParseToggle(rPr.Element(W + "b"));
                info.Italic = ParseToggle(rPr.Element(W + "i"));
                info.FontSize = ParseFontSize(rPr.Element(W + "sz"));
                info.Color = ParseColor(rPr.Element(W + "color"));
            }

            map[id] = info;
        }
        return map;
    }

    private static Dictionary<string, TextMarkerStyle> ParseNumberingFormats(XDocument? numberingXml)
    {
        var result = new Dictionary<string, TextMarkerStyle>(StringComparer.Ordinal);
        if (numberingXml?.Root == null) return result;

        var abstractMap = new Dictionary<string, TextMarkerStyle>(StringComparer.Ordinal);
        foreach (var abs in numberingXml.Root.Elements(W + "abstractNum"))
        {
            string? absId = abs.Attribute(W + "abstractNumId")?.Value;
            if (string.IsNullOrEmpty(absId)) continue;

            var lvl0 = abs.Elements(W + "lvl").FirstOrDefault(l => l.Attribute(W + "ilvl")?.Value == "0")
                       ?? abs.Element(W + "lvl");
            string? fmt = lvl0?.Element(W + "numFmt")?.Attribute(W + "val")?.Value;

            abstractMap[absId] = fmt switch
            {
                "bullet" => TextMarkerStyle.Disc,
                "decimal" => TextMarkerStyle.Decimal,
                "lowerLetter" => TextMarkerStyle.LowerLatin,
                "upperLetter" => TextMarkerStyle.UpperLatin,
                "lowerRoman" => TextMarkerStyle.LowerRoman,
                "upperRoman" => TextMarkerStyle.UpperRoman,
                _ => TextMarkerStyle.Disc
            };
        }

        foreach (var num in numberingXml.Root.Elements(W + "num"))
        {
            string? numId = num.Attribute(W + "numId")?.Value;
            string? absId = num.Element(W + "abstractNumId")?.Attribute(W + "val")?.Value;
            if (!string.IsNullOrEmpty(numId) && !string.IsNullOrEmpty(absId) &&
                abstractMap.TryGetValue(absId, out var marker))
            {
                result[numId] = marker;
            }
        }

        return result;
    }

    private static List CreateWpfList(string numId, Dictionary<string, TextMarkerStyle> formats)
    {
        var marker = formats.TryGetValue(numId, out var m) ? m : TextMarkerStyle.Disc;
        return new List
        {
            MarkerStyle = marker,
            Margin = new Thickness(0, 4, 0, 8),
            Padding = new Thickness(24, 0, 0, 0)
        };
    }

    private static Paragraph BuildParagraph(
        XElement pElement,
        Dictionary<string, StyleInfo> styles,
        Dictionary<string, string> relationships,
        Dictionary<string, BitmapSource> imagesCache,
        ref int wordCount,
        ref int imageCount,
        bool isListItem)
    {
        var para = new Paragraph
        {
            Margin = isListItem ? new Thickness(0, 2, 0, 2) : new Thickness(0, 0, 0, 8)
        };

        var pPr = pElement.Element(W + "pPr");
        string? styleId = pPr?.Element(W + "pStyle")?.Attribute(W + "val")?.Value;

        // Заголовки
        ApplyHeadingDefaults(para, styleId);

        if (pPr != null)
        {
            var jc = pPr.Element(W + "jc")?.Attribute(W + "val")?.Value;
            para.TextAlignment = jc switch
            {
                "center" => TextAlignment.Center,
                "right" => TextAlignment.Right,
                "both" => TextAlignment.Justify,
                _ => TextAlignment.Left
            };

            var spacing = pPr.Element(W + "spacing");
            if (spacing != null)
            {
                double top = ParseTwips(spacing.Attribute(W + "before")?.Value, para.Margin.Top);
                double bottom = ParseTwips(spacing.Attribute(W + "after")?.Value, para.Margin.Bottom);
                para.Margin = new Thickness(para.Margin.Left, top, para.Margin.Right, bottom);
            }

            var ind = pPr.Element(W + "ind");
            if (ind != null && !isListItem)
            {
                double leftInd = ParseTwips(ind.Attribute(W + "left")?.Value, 0);
                double firstLine = ParseTwips(ind.Attribute(W + "firstLine")?.Value, 0);
                if (leftInd > 0)
                {
                    para.Margin = new Thickness(leftInd, para.Margin.Top, para.Margin.Right, para.Margin.Bottom);
                }
                if (firstLine > 0)
                {
                    para.TextIndent = firstLine;
                }
            }
        }

        StyleInfo? resolvedStyle = ResolveStyle(styleId, styles);

        foreach (var child in pElement.Elements())
        {
            if (child.Name == W + "r")
            {
                AppendRunToInlines(para.Inlines, child, resolvedStyle, relationships, imagesCache, ref wordCount, ref imageCount);
            }
            else if (child.Name == W + "hyperlink")
            {
                string? rId = child.Attribute(R + "id")?.Value;
                if (!string.IsNullOrEmpty(rId) && relationships.TryGetValue(rId, out string? targetUrl) &&
                    Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri))
                {
                    var hyperlink = new Hyperlink
                    {
                        NavigateUri = uri,
                        Foreground = new SolidColorBrush(Color.FromRgb(9, 105, 218))
                    };
                    hyperlink.RequestNavigate += (_, args) =>
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo(args.Uri.AbsoluteUri) { UseShellExecute = true });
                        }
                        catch { }
                        args.Handled = true;
                    };

                    foreach (var runEl in child.Elements(W + "r"))
                    {
                        AppendRunToInlines(hyperlink.Inlines, runEl, resolvedStyle, relationships, imagesCache, ref wordCount, ref imageCount);
                    }
                    para.Inlines.Add(hyperlink);
                }
                else
                {
                    foreach (var runEl in child.Elements(W + "r"))
                    {
                        AppendRunToInlines(para.Inlines, runEl, resolvedStyle, relationships, imagesCache, ref wordCount, ref imageCount);
                    }
                }
            }
        }

        return para;
    }

    private static void ApplyHeadingDefaults(Paragraph para, string? styleId)
    {
        if (string.IsNullOrEmpty(styleId)) return;

        switch (styleId.ToLowerInvariant())
        {
            case "title":
                para.FontSize = 26;
                para.FontWeight = FontWeights.Bold;
                para.Margin = new Thickness(0, 6, 0, 12);
                break;
            case "subtitle":
                para.FontSize = 17;
                para.Foreground = new SolidColorBrush(Color.FromRgb(87, 96, 106));
                para.Margin = new Thickness(0, 0, 0, 12);
                break;
            case "heading1":
            case "1":
                para.FontSize = 22;
                para.FontWeight = FontWeights.Bold;
                para.Foreground = new SolidColorBrush(Color.FromRgb(20, 58, 102));
                para.Margin = new Thickness(0, 14, 0, 6);
                break;
            case "heading2":
            case "2":
                para.FontSize = 18;
                para.FontWeight = FontWeights.SemiBold;
                para.Foreground = new SolidColorBrush(Color.FromRgb(30, 78, 132));
                para.Margin = new Thickness(0, 12, 0, 5);
                break;
            case "heading3":
            case "3":
                para.FontSize = 15.5;
                para.FontWeight = FontWeights.SemiBold;
                para.Foreground = new SolidColorBrush(Color.FromRgb(36, 41, 47));
                para.Margin = new Thickness(0, 10, 0, 4);
                break;
        }
    }

    private static StyleInfo? ResolveStyle(string? styleId, Dictionary<string, StyleInfo> styles)
    {
        if (string.IsNullOrEmpty(styleId) || !styles.TryGetValue(styleId, out var current))
        {
            return null;
        }

        var merged = new StyleInfo
        {
            FontSize = current.FontSize,
            Bold = current.Bold,
            Italic = current.Italic,
            Color = current.Color
        };

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { styleId };
        string? parentId = current.BasedOn;
        while (!string.IsNullOrEmpty(parentId) && visited.Add(parentId) && styles.TryGetValue(parentId, out var parent))
        {
            merged.FontSize ??= parent.FontSize;
            merged.Bold ??= parent.Bold;
            merged.Italic ??= parent.Italic;
            merged.Color ??= parent.Color;
            parentId = parent.BasedOn;
        }

        return merged;
    }

    private static void AppendRunToInlines(
        InlineCollection inlines,
        XElement runEl,
        StyleInfo? paraStyle,
        Dictionary<string, string> relationships,
        Dictionary<string, BitmapSource> imagesCache,
        ref int wordCount,
        ref int imageCount)
    {
        var rPr = runEl.Element(W + "rPr");

        bool? bold = ParseToggle(rPr?.Element(W + "b")) ?? paraStyle?.Bold;
        bool? italic = ParseToggle(rPr?.Element(W + "i")) ?? paraStyle?.Italic;
        double? fontSize = ParseFontSize(rPr?.Element(W + "sz")) ?? paraStyle?.FontSize;
        Color? color = ParseColor(rPr?.Element(W + "color")) ?? paraStyle?.Color;
        string? underline = rPr?.Element(W + "u")?.Attribute(W + "val")?.Value;
        bool? strike = ParseToggle(rPr?.Element(W + "strike"));
        string? vertAlign = rPr?.Element(W + "vertAlign")?.Attribute(W + "val")?.Value;
        string? highlight = rPr?.Element(W + "highlight")?.Attribute(W + "val")?.Value;
        string? fontFamily = rPr?.Element(W + "rFonts")?.Attribute(W + "ascii")?.Value
                          ?? rPr?.Element(W + "rFonts")?.Attribute(W + "hAnsi")?.Value;

        foreach (var node in runEl.Elements())
        {
            if (node.Name == W + "t")
            {
                string text = node.Value;
                if (string.IsNullOrEmpty(text)) continue;

                wordCount += CountWords(text);

                var run = new Run(text);
                if (bold == true) run.FontWeight = FontWeights.Bold;
                if (italic == true) run.FontStyle = FontStyles.Italic;
                if (fontSize.HasValue) run.FontSize = fontSize.Value;
                if (color.HasValue) run.Foreground = new SolidColorBrush(color.Value);
                if (!string.IsNullOrEmpty(fontFamily))
                {
                    try { run.FontFamily = new FontFamily(fontFamily); } catch { }
                }

                if (!string.IsNullOrEmpty(underline) && underline != "none")
                {
                    run.TextDecorations.Add(TextDecorations.Underline);
                }
                if (strike == true)
                {
                    run.TextDecorations.Add(TextDecorations.Strikethrough);
                }
                if (vertAlign == "superscript")
                {
                    run.BaselineAlignment = BaselineAlignment.Superscript;
                    run.FontSize = (fontSize ?? 14.5) * 0.72;
                }
                else if (vertAlign == "subscript")
                {
                    run.BaselineAlignment = BaselineAlignment.Subscript;
                    run.FontSize = (fontSize ?? 14.5) * 0.72;
                }

                var highlightBrush = ParseHighlightBrush(highlight);
                if (highlightBrush != null)
                {
                    run.Background = highlightBrush;
                }

                inlines.Add(run);
            }
            else if (node.Name == W + "tab")
            {
                inlines.Add(new Run("\t"));
            }
            else if (node.Name == W + "br")
            {
                inlines.Add(new LineBreak());
            }
            else if (node.Name == W + "drawing" || node.Name == W + "pict")
            {
                var imgInline = TryBuildImageInline(node, relationships, imagesCache);
                if (imgInline != null)
                {
                    inlines.Add(imgInline);
                    imageCount++;
                }
            }
        }
    }

    private static InlineUIContainer? TryBuildImageInline(
        XElement drawingOrPict,
        Dictionary<string, string> relationships,
        Dictionary<string, BitmapSource> imagesCache)
    {
        string? embedId = drawingOrPict.Descendants(A + "blip").FirstOrDefault()?.Attribute(R + "embed")?.Value
                       ?? drawingOrPict.Descendants(V + "imagedata").FirstOrDefault()?.Attribute(R + "id")?.Value;

        if (string.IsNullOrEmpty(embedId) || !relationships.TryGetValue(embedId, out string? target))
        {
            return null;
        }

        string normalized = target.TrimStart('/').Replace('\\', '/');
        if (!normalized.StartsWith("word/", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "word/" + normalized;
        }

        if (!imagesCache.TryGetValue(normalized, out var bmp))
        {
            return null;
        }

        double widthDip = bmp.PixelWidth;
        double heightDip = bmp.PixelHeight;

        // Читаем размеры из wp:extent (в EMU: 1 дюйм = 914400 EMU = 96 DIP)
        var extent = drawingOrPict.Descendants(Wp + "extent").FirstOrDefault();
        if (extent != null &&
            long.TryParse(extent.Attribute("cx")?.Value, out long cx) &&
            long.TryParse(extent.Attribute("cy")?.Value, out long cy) &&
            cx > 0 && cy > 0)
        {
            widthDip = cx / 9525.0;
            heightDip = cy / 9525.0;
        }

        var img = new Image
        {
            Source = bmp,
            MaxWidth = Math.Min(640, Math.Max(40, widthDip)),
            MaxHeight = Math.Min(560, Math.Max(40, heightDip)),
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 4, 0, 4)
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        return new InlineUIContainer(img);
    }

    private static Table BuildTable(
        XElement tblElement,
        Dictionary<string, StyleInfo> styles,
        Dictionary<string, string> relationships,
        Dictionary<string, BitmapSource> imagesCache,
        ref int wordCount,
        ref int imageCount)
    {
        var borderBrush = new SolidColorBrush(Color.FromRgb(208, 215, 222));
        borderBrush.Freeze();

        var table = new Table
        {
            CellSpacing = 0,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 8, 0, 12)
        };

        var rowGroup = new TableRowGroup();
        table.RowGroups.Add(rowGroup);

        int maxCols = 0;
        bool isFirstRow = true;

        foreach (var tr in tblElement.Elements(W + "tr"))
        {
            var row = new TableRow();
            int colCount = 0;

            foreach (var tc in tr.Elements(W + "tc"))
            {
                var tcPr = tc.Element(W + "tcPr");
                int gridSpan = 1;
                if (int.TryParse(tcPr?.Element(W + "gridSpan")?.Attribute(W + "val")?.Value, out int parsedSpan) && parsedSpan > 1)
                {
                    gridSpan = parsedSpan;
                }

                Color? shadingColor = ParseColor(tcPr?.Element(W + "shd"), W + "fill");
                var cell = new TableCell
                {
                    ColumnSpan = gridSpan,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0.5),
                    Padding = new Thickness(8, 5, 8, 5),
                    Background = shadingColor.HasValue
                        ? new SolidColorBrush(shadingColor.Value)
                        : (isFirstRow ? new SolidColorBrush(Color.FromRgb(246, 248, 250)) : Brushes.Transparent)
                };

                foreach (var p in tc.Elements(W + "p"))
                {
                    var para = BuildParagraph(p, styles, relationships, imagesCache, ref wordCount, ref imageCount, isListItem: true);
                    para.Margin = new Thickness(0, 1, 0, 1);
                    cell.Blocks.Add(para);
                }

                if (cell.Blocks.Count == 0)
                {
                    cell.Blocks.Add(new Paragraph { Margin = new Thickness(0) });
                }

                row.Cells.Add(cell);
                colCount += gridSpan;
            }

            if (colCount > maxCols) maxCols = colCount;
            rowGroup.Rows.Add(row);
            isFirstRow = false;
        }

        for (int i = 0; i < maxCols; i++)
        {
            table.Columns.Add(new TableColumn());
        }

        return table;
    }

    private static bool? ParseToggle(XElement? el)
    {
        if (el == null) return null;
        string? val = el.Attribute(W + "val")?.Value;
        if (string.IsNullOrEmpty(val)) return true;
        return val != "0" && !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static double? ParseFontSize(XElement? szEl)
    {
        string? val = szEl?.Attribute(W + "val")?.Value;
        if (double.TryParse(val, out double halfPoints) && halfPoints > 0)
        {
            // Word хранит размер в half-points (1/2 pt). Переводим pt в WPF DIPs (96/72)
            return (halfPoints / 2.0) * (96.0 / 72.0);
        }
        return null;
    }

    private static Color? ParseColor(XElement? el, XName? attrName = null)
    {
        if (el == null) return null;
        string? hex = el.Attribute(attrName ?? (W + "val"))?.Value;
        if (string.IsNullOrEmpty(hex) ||
            string.Equals(hex, "auto", StringComparison.OrdinalIgnoreCase) ||
            hex.Length != 6)
        {
            return null;
        }

        if (byte.TryParse(hex.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(hex.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(hex.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return Color.FromRgb(r, g, b);
        }
        return null;
    }

    private static Brush? ParseHighlightBrush(string? name) => name?.ToLowerInvariant() switch
    {
        "yellow" => new SolidColorBrush(Color.FromRgb(255, 245, 157)),
        "green" => new SolidColorBrush(Color.FromRgb(185, 246, 202)),
        "cyan" => new SolidColorBrush(Color.FromRgb(178, 235, 242)),
        "magenta" => new SolidColorBrush(Color.FromRgb(248, 187, 208)),
        "red" => new SolidColorBrush(Color.FromRgb(255, 205, 210)),
        "lightgray" => new SolidColorBrush(Color.FromRgb(224, 224, 224)),
        _ => null
    };

    private static double ParseTwips(string? val, double fallback)
    {
        if (double.TryParse(val, out double twips) && twips >= 0)
        {
            return twips / 15.0; // 1 pt = 20 twips, 1 DIP = 15 twips
        }
        return fallback;
    }

    private static int CountWords(string text)
    {
        int count = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }
        return count;
    }
}
