using Splitter;
using Splitter.Services;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Splitter.Services;

public static class Service
{
    public static Encoding DetectEncoding(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        var buf = new byte[8192];
        var n = fs.Read(buf, 0, buf.Length);

        if (n >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) return new UTF8Encoding(false);
        if (n >= 2 && buf[0] == 0xFF && buf[1] == 0xFE) return Encoding.Unicode;
        if (n >= 2 && buf[0] == 0xFE && buf[1] == 0xFF) return Encoding.BigEndianUnicode;

        var text = Encoding.ASCII.GetString(buf, 0, n);
        var m = Regex.Match(text, @"<\?xml[^>]*encoding\s*=\s*[""']([^""']+)[""']");
        if (m.Success)
        {
            var name = m.Groups[1].Value.ToLowerInvariant();
            return name switch
            {
                "utf-8" => new UTF8Encoding(false),
                "windows-1251" => Encoding.GetEncoding(1251),
                _ => new UTF8Encoding(false)
            };
        }
        return new UTF8Encoding(false);
    }

    private static XmlReaderSettings ReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        CheckCharacters = false,
        CloseInput = true,
        IgnoreWhitespace = false
    };

    private static XmlWriterSettings FileWriterSettings() => new()
    {
        Encoding = new UTF8Encoding(false),
        OmitXmlDeclaration = false,
        Indent = true,
        IndentChars = "\t",
        NewLineHandling = NewLineHandling.Replace,
        NewLineChars = "\n",
        CheckCharacters = false,
        CloseOutput = true
    };

    private static XmlWriterSettings BufferWriterSettings() => new()
    {
        OmitXmlDeclaration = true,
        Indent = true,
        IndentChars = "\t",
        NewLineHandling = NewLineHandling.Replace,
        NewLineChars = "\n",
        CheckCharacters = false,
        CloseOutput = false
    };

    private static string BufferElement(XmlReader reader)
    {
        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, BufferWriterSettings()))
        {
            w.WriteNode(reader, false);
        }
        return sb.ToString();
    }

    private static void SkipToOffers(XmlReader reader)
    {
        reader.MoveToContent();
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offers")
            {
                reader.Read();
                return;
            }
        }
        throw new InvalidDataException("No <offers> block found");
    }

    public static AnalysisResult Analyze(string filePath, Encoding encoding)
    {
        var result = new AnalysisResult();
        var categories = new List<CategoryInfo>();
        var categoriesById = new Dictionary<int, CategoryInfo>();
        var children = new Dictionary<int, List<int>>();
        var roots = new List<int>();
        var offerCountByCat = new Dictionary<int, int>();

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "yml_catalog")
                throw new InvalidDataException("Not a YML/XML catalog (<yml_catalog> not found)");

            bool foundCategories = false;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "categories")
                {
                    foundCategories = true;
                    break;
                }
            }
            if (!foundCategories) throw new InvalidDataException("No <categories> block");

            reader.Read();
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "categories"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "category")
                {
                    var idStr = reader.GetAttribute("id");
                    if (idStr == null) { reader.Skip(); continue; }
                    var id = int.Parse(idStr, CultureInfo.InvariantCulture);
                    var parentStr = reader.GetAttribute("parentId");
                    int? parentId = parentStr != null ? int.Parse(parentStr, CultureInfo.InvariantCulture) : null;
                    var name = reader.ReadElementContentAsString();

                    var cat = new CategoryInfo(id, name, parentId);
                    categories.Add(cat);
                    categoriesById[id] = cat;
                    if (parentId.HasValue)
                    {
                        if (!children.TryGetValue(parentId.Value, out var list))
                            children[parentId.Value] = list = new List<int>();
                        list.Add(id);
                    }
                    else roots.Add(id);
                    continue;
                }
                reader.Read();
            }
        }

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            SkipToOffers(reader);
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offers"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offer")
                {
                    result.TotalOffers++;
                    var raw = BufferElement(reader);
                    var el = XElement.Parse(raw);

                    var catIdStr = el.Element("categoryId")?.Value.Trim();
                    int? catId = int.TryParse(catIdStr, out var c) ? c : null;

                    var priceEl = el.Element("price");
                    var priceEmpty = priceEl == null || string.IsNullOrWhiteSpace(priceEl.Value);
                    if (priceEmpty) result.OffersWithEmptyPrice++;

                    var hasQty = el.Element("count") != null || el.Element("quantity") != null || el.Element("stock") != null;
                    if (!hasQty) result.OffersWithMissingQuantity++;

                    if (catId == null)
                    {
                        result.OffersWithMissingCategoryId++;
                        result.OrphanOffers++;
                    }
                    else if (!categoriesById.ContainsKey(catId.Value))
                    {
                        result.OrphanOffers++;
                    }
                    else
                    {
                        offerCountByCat[catId.Value] = offerCountByCat.GetValueOrDefault(catId.Value) + 1;
                    }
                    continue;
                }
                reader.Read();
            }
        }

        result.TotalCategories = categories.Count;
        result.TotalRootCategories = roots.Count;

        foreach (var rootId in roots)
        {
            var branch = new HashSet<int> { rootId };
            var stack = new Stack<int>(); stack.Push(rootId);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (children.TryGetValue(cur, out var kids))
                    foreach (var k in kids)
                        if (branch.Add(k)) stack.Push(k);
            }
            var childCount = branch.Count - 1;
            var offerCount = 0;
            foreach (var cid in branch) offerCount += offerCountByCat.GetValueOrDefault(cid, 0);

            var name = categoriesById[rootId].Name;
            if (offerCount == 0)
                result.EmptyRootCategories.Add(new EmptyRootCategory(rootId, name, childCount));
            else
                result.RootCategories.Add(new RootCategoryInfo(rootId, name, childCount, offerCount));
        }

        return result;
    }

    public static SplitResult Split(string filePath, string outputDir, Encoding encoding, SplitOptions options)
    {
        foreach (var f in Directory.GetFiles(outputDir, "*.xml"))
        {
            if (Path.GetFileName(f).ToLower() != "input.xml")
                File.Delete(f);
        }
        foreach (var f in Directory.GetFiles(outputDir, "foxweld_split_*.zip")) File.Delete(f);

        var categories = new List<CategoryInfo>();
        var categoriesById = new Dictionary<int, CategoryInfo>();
        var children = new Dictionary<int, List<int>>();
        var roots = new List<int>();
        string? ymlDate = null;
        var shopChildren = new List<string>();

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "yml_catalog")
                throw new InvalidDataException("Not a YML/XML catalog");

            ymlDate = reader.GetAttribute("date");

            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "shop") break;

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement) break;
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "categories") break;
                shopChildren.Add(BufferElement(reader));
            }

            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "categories")
                throw new InvalidDataException("No <categories> block");

            reader.Read();
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "categories"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "category")
                {
                    var idStr = reader.GetAttribute("id")!;
                    var id = int.Parse(idStr, CultureInfo.InvariantCulture);
                    var parentStr = reader.GetAttribute("parentId");
                    int? parentId = parentStr != null ? int.Parse(parentStr, CultureInfo.InvariantCulture) : null;
                    var name = reader.ReadElementContentAsString();

                    var cat = new CategoryInfo(id, name, parentId);
                    categories.Add(cat);
                    categoriesById[id] = cat;
                    if (parentId.HasValue)
                    {
                        if (!children.TryGetValue(parentId.Value, out var list))
                            children[parentId.Value] = list = new List<int>();
                        list.Add(id);
                    }
                    else roots.Add(id);
                    continue;
                }
                reader.Read();
            }
        }

        var catToRoot = new Dictionary<int, int>();
        var rootBranches = new Dictionary<int, HashSet<int>>();
        foreach (var rootId in roots)
        {
            var branch = new HashSet<int> { rootId };
            var stack = new Stack<int>(); stack.Push(rootId);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (children.TryGetValue(cur, out var kids))
                    foreach (var k in kids)
                        if (branch.Add(k)) stack.Push(k);
            }
            rootBranches[rootId] = branch;
            foreach (var cid in branch) catToRoot[cid] = rootId;
        }

        var offersPerRoot = new Dictionary<int, int>();
        var orphans = 0;

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            SkipToOffers(reader);
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offers"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offer")
                {
                    var raw = BufferElement(reader);
                    var el = XElement.Parse(raw);
                    var catIdStr = el.Element("categoryId")?.Value.Trim();
                    int? catId = int.TryParse(catIdStr, out var c) ? c : null;
                    if (catId.HasValue && catToRoot.TryGetValue(catId.Value, out var rootId))
                        offersPerRoot[rootId] = offersPerRoot.GetValueOrDefault(rootId) + 1;
                    else
                        orphans++;
                    continue;
                }
                reader.Read();
            }
        }

        var writers = new Dictionary<int, XmlWriter>();
        var fileNames = new Dictionary<int, string>();
        var filePaths = new Dictionary<int, string>();
        var fileOfferCount = new Dictionary<int, int>();

        foreach (var rootId in roots)
        {
            if (offersPerRoot.GetValueOrDefault(rootId) == 0) continue;

            var cat = categoriesById[rootId];
            var baseName = $"{rootId}_{Translit.ToFilenamePart(cat.Name)}";
            var fileName = $"{baseName}.xml";
            var fullPath = Path.Combine(outputDir, fileName);
            var suffix = 1;
            while (File.Exists(fullPath))
            {
                fileName = $"{baseName}_{suffix}.xml";
                fullPath = Path.Combine(outputDir, fileName);
                suffix++;
            }

            var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write);
            var writer = XmlWriter.Create(stream, FileWriterSettings());
            writers[rootId] = writer;
            fileNames[rootId] = fileName;
            filePaths[rootId] = fullPath;
            fileOfferCount[rootId] = 0;

            WriteHeader(writer, ymlDate, shopChildren, categories, rootBranches[rootId]);
        }

        XmlWriter? orphanWriter = null;
        string? orphanPath = null;
        if (orphans > 0)
        {
            orphanPath = Path.Combine(outputDir, "_orphans.xml");
            var stream = new FileStream(orphanPath, FileMode.Create, FileAccess.Write);
            orphanWriter = XmlWriter.Create(stream, FileWriterSettings());
            var allIds = new HashSet<int>(categoriesById.Keys);
            WriteHeader(orphanWriter, ymlDate, shopChildren, categories, allIds);
        }

        var priceEmptyInResult = 0;
        var hasDefaultPrice = !string.IsNullOrWhiteSpace(options.DefaultPrice);
        var hasDefaultQty = !string.IsNullOrWhiteSpace(options.DefaultQuantity);
        var hasQtyTag = !string.IsNullOrWhiteSpace(options.QuantityTag);

        using (var fs = File.OpenRead(filePath))
        using (var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true))
        using (var reader = XmlReader.Create(sr, ReaderSettings()))
        {
            SkipToOffers(reader);
            while (!reader.EOF && !(reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offers"))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "offer")
                {
                    var raw = BufferElement(reader);
                    var el = XElement.Parse(raw);
                    var catIdStr = el.Element("categoryId")?.Value.Trim();
                    int? catId = int.TryParse(catIdStr, out var c) ? c : null;
                    int? rootId = (catId.HasValue && catToRoot.TryGetValue(catId.Value, out var r)) ? r : null;

                    var target = (rootId.HasValue && writers.TryGetValue(rootId.Value, out var w)) ? w : orphanWriter;
                    if (target == null) continue;

                    var hasExistingQty = el.Element("count") != null
                                       || el.Element("quantity") != null
                                       || el.Element("stock") != null;

                    var priceEl = el.Element("price");
                    var priceEmpty = priceEl == null || string.IsNullOrWhiteSpace(priceEl.Value);
                    if (priceEmpty && !hasDefaultPrice) priceEmptyInResult++;

                    using (var srOffer = new StringReader(raw))
                    using (var offerReader = XmlReader.Create(srOffer, ReaderSettings()))
                    {
                        offerReader.MoveToContent();
                        WriteOfferStreaming(target, offerReader, options, hasExistingQty,
                            hasDefaultPrice, hasDefaultQty, hasQtyTag);
                    }

                    if (rootId.HasValue) fileOfferCount[rootId.Value] = fileOfferCount.GetValueOrDefault(rootId.Value) + 1;
                    continue;
                }
                reader.Read();
            }
        }

        foreach (var writer in writers.Values)
        {
            writer.WriteRaw("\n");
            writer.WriteEndElement();
            writer.WriteRaw("\n");
            writer.WriteEndElement();
            writer.WriteRaw("\n");
            writer.WriteEndElement();
            writer.Dispose();
        }
        if (orphanWriter != null)
        {
            orphanWriter.WriteRaw("\n");
            orphanWriter.WriteEndElement();
            orphanWriter.WriteRaw("\n");
            orphanWriter.WriteEndElement();
            orphanWriter.WriteRaw("\n");
            orphanWriter.WriteEndElement();
            orphanWriter.Dispose();
        }

        var result = new SplitResult
        {
            OrphanOffers = orphans,
            OrphansFileCreated = orphans > 0,
            OffersWithEmptyPriceInResult = priceEmptyInResult
        };

        foreach (var rootId in roots)
        {
            if (!filePaths.ContainsKey(rootId))
            {
                result.EmptyRootCategories.Add(new EmptyRootCategory(
                    rootId, categoriesById[rootId].Name, rootBranches[rootId].Count - 1));
                continue;
            }
            result.Files.Add(new SplitFileReport
            {
                FileName = fileNames[rootId],
                RootCategoryId = rootId,
                RootCategoryName = categoriesById[rootId].Name,
                ChildCategoryCount = rootBranches[rootId].Count - 1,
                OfferCount = fileOfferCount[rootId]
            });
        }

        var zipName = $"foxweld_split_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
        var zipPath = Path.Combine(outputDir, zipName);
        using (var zipStream = File.Create(zipPath))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            foreach (var path in filePaths.Values)
                archive.CreateEntryFromFile(path, Path.GetFileName(path));
            if (orphanPath != null && File.Exists(orphanPath))
                archive.CreateEntryFromFile(orphanPath, Path.GetFileName(orphanPath));
        }
        result.ZipFileName = zipName;

        return result;
    }

    private static void WriteHeader(XmlWriter writer, string? ymlDate, List<string> shopChildren,
        List<CategoryInfo> allCategories, HashSet<int> branchIds)
    {
        writer.WriteStartDocument();
        writer.WriteStartElement("yml_catalog");
        if (ymlDate != null) writer.WriteAttributeString("date", ymlDate);
        writer.WriteRaw("\n");
        writer.WriteStartElement("shop");
        foreach (var child in shopChildren)
        {
            writer.WriteRaw("\n");
            writer.WriteRaw(child);
        }

        writer.WriteRaw("\n");
        writer.WriteStartElement("categories");
        foreach (var cat in allCategories)
        {
            if (!branchIds.Contains(cat.Id)) continue;
            writer.WriteRaw("\n\t");
            writer.WriteStartElement("category");
            writer.WriteAttributeString("id", cat.Id.ToString(CultureInfo.InvariantCulture));
            if (cat.ParentId.HasValue)
                writer.WriteAttributeString("parentId", cat.ParentId.Value.ToString(CultureInfo.InvariantCulture));
            writer.WriteString(cat.Name);
            writer.WriteEndElement();
        }
        writer.WriteRaw("\n");
        writer.WriteEndElement();
        writer.WriteRaw("\n");
        writer.WriteStartElement("offers");
    }

    private static void WriteOfferStreaming(
        XmlWriter writer, XmlReader reader, SplitOptions options,
        bool hasExistingQty, bool hasDefaultPrice, bool hasDefaultQty, bool hasQtyTag)
    {
        writer.WriteRaw("\n");
        writer.WriteStartElement("offer");
        if (reader.HasAttributes)
        {
            for (int i = 0; i < reader.AttributeCount; i++)
            {
                reader.MoveToAttribute(i);
                writer.WriteAttributeString(reader.Name, reader.Value);
            }
            reader.MoveToElement();
        }

        if (reader.IsEmptyElement)
        {
            writer.WriteEndElement();
            reader.Read();
            return;
        }

        reader.Read();
        bool priceWritten = false;
        bool qtyInserted = false;

        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offer") break;

            if (reader.NodeType == XmlNodeType.Element)
            {
                var name = reader.LocalName;

                if (name == "price")
                {
                    var val = reader.ReadElementContentAsString();
                    writer.WriteStartElement("price");
                    if (!string.IsNullOrWhiteSpace(val)) writer.WriteString(val);
                    else if (hasDefaultPrice) writer.WriteString(options.DefaultPrice!);
                    writer.WriteFullEndElement();
                    priceWritten = true;
                    continue;
                }

                if (name == "currencyId")
                {
                    var val = reader.ReadElementContentAsString();
                    writer.WriteStartElement("currencyId");
                    if (!string.IsNullOrEmpty(val)) writer.WriteString(val);
                    writer.WriteEndElement();

                    if (!hasExistingQty && !qtyInserted && hasQtyTag && hasDefaultQty)
                    {
                        writer.WriteRaw("\n   ");
                        writer.WriteElementString(options.QuantityTag!, options.DefaultQuantity!);
                        qtyInserted = true;
                    }
                    continue;
                }

                if (name is "count" or "quantity" or "stock")
                {
                    var val = reader.ReadElementContentAsString();
                    writer.WriteStartElement(name);
                    if (!string.IsNullOrWhiteSpace(val)) writer.WriteString(val);
                    else if (hasDefaultQty) writer.WriteString(options.DefaultQuantity!);
                    writer.WriteEndElement();
                    qtyInserted = true;
                    continue;
                }

                writer.WriteNode(reader, false);
                continue;
            }

            if (reader.NodeType == XmlNodeType.EndElement)
            {
                reader.Read();
                continue;
            }

            switch (reader.NodeType)
            {
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    writer.WriteWhitespace(reader.Value); break;
                case XmlNodeType.Text:
                    writer.WriteString(reader.Value); break;
                case XmlNodeType.CDATA:
                    writer.WriteCData(reader.Value); break;
                case XmlNodeType.Comment:
                    writer.WriteComment(reader.Value); break;
            }
            reader.Read();
        }

        if (!priceWritten && hasDefaultPrice)
        {
            writer.WriteStartElement("price");
            writer.WriteString(options.DefaultPrice!);
            writer.WriteFullEndElement();
        }

        writer.WriteEndElement();
        reader.Read();
    }
}