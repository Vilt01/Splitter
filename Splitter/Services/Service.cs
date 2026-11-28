using Splitter;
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

    // ==== Нормализация param name/value ====

    private static string NormalizeParamName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new StringBuilder(name.Length);
        bool lastWasSpace = false;
        foreach (var c in name)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace) { sb.Append(' '); lastWasSpace = true; }
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim().TrimEnd(':').TrimEnd();
    }

    private static string NormalizeParamValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(value.Length);
        bool lastWasSpace = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace) { sb.Append(' '); lastWasSpace = true; }
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    // ==== Analyze ====

    public static AnalysisResult Analyze(string filePath, Encoding encoding)
    {
        var result = new AnalysisResult();
        var categories = new List<CategoryInfo>();
        var categoriesById = new Dictionary<int, CategoryInfo>();
        var children = new Dictionary<int, List<int>>();
        var roots = new List<int>();
        var offerCountByCat = new Dictionary<int, int>();
        var uniqueParams = new Dictionary<string, UniqueParamInfo>();
        var artifactAggregation = new Dictionary<(string Type, string Before, string After), int>();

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

                    var perOfferDirtyName = new Dictionary<string, string>();
                    var perOfferDirtyValue = new Dictionary<string, string>();
                    var perOfferDuplicates = new HashSet<(string Name, string Value)>();
                    var perOfferSeenParams = new HashSet<(string Name, string Value)>();

                    foreach (var p in el.Elements("param"))
                    {
                        var rawName = p.Attribute("name")?.Value ?? "";
                        var rawValue = p.Value;
                        var normName = NormalizeParamName(rawName);
                        var normValue = NormalizeParamValue(rawValue);

                        if (!string.IsNullOrEmpty(normName))
                        {
                            if (!uniqueParams.TryGetValue(normName, out var info))
                            {
                                info = new UniqueParamInfo { Name = normName };
                                uniqueParams[normName] = info;
                            }
                            info.Count++;
                            if (!string.IsNullOrEmpty(normValue) && info.Examples.Count < 3 && !info.Examples.Contains(normValue))
                                info.Examples.Add(normValue);
                        }

                        if (rawName != normName && !perOfferDirtyName.ContainsKey(rawName))
                            perOfferDirtyName[rawName] = normName;
                        if (rawValue != normValue && !perOfferDirtyValue.ContainsKey(rawValue))
                            perOfferDirtyValue[rawValue] = normValue;
                        if (!perOfferSeenParams.Add((normName, normValue)))
                            perOfferDuplicates.Add((normName, normValue));
                    }

                    foreach (var kv in perOfferDirtyName)
                        IncArtifact(artifactAggregation, "DirtyName", kv.Key, kv.Value);
                    foreach (var kv in perOfferDirtyValue)
                        IncArtifact(artifactAggregation, "DirtyValue", kv.Key, kv.Value);
                    foreach (var dup in perOfferDuplicates)
                        IncArtifact(artifactAggregation, "DuplicateInOffer", $"{dup.Name} = {dup.Value}", "—");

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
        result.UniqueParams = uniqueParams.Values.ToList();
        result.Artifacts = artifactAggregation
            .Select(kv => new ArtifactInfo(kv.Key.Type, kv.Key.Before, kv.Key.After, kv.Value))
            .OrderByDescending(a => a.OfferCount)
            .ThenBy(a => a.Type)
            .ToList();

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

    private static void IncArtifact(
        Dictionary<(string Type, string Before, string After), int> agg,
        string type, string before, string after)
    {
        var key = (type, before, after);
        agg[key] = agg.GetValueOrDefault(key) + 1;
    }

    // ==== Split ====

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
        var rootOffersRaw = new Dictionary<int, List<string>>();
        foreach (var rootId in roots) rootOffersRaw[rootId] = new List<string>();
        var orphanOffersRaw = new List<string>();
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
                    {
                        offersPerRoot[rootId] = offersPerRoot.GetValueOrDefault(rootId) + 1;
                        rootOffersRaw[rootId].Add(raw);
                    }
                    else
                    {
                        orphans++;
                        orphanOffersRaw.Add(raw);
                    }
                    continue;
                }
                reader.Read();
            }
        }

        var ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var zipFileNames = new List<string>();
        var paramsCoveredAtMap = new Dictionary<int, int>();
        foreach (var rootId in roots) paramsCoveredAtMap[rootId] = 0;

        int priceEmptyInResult = 0;

        if (options.SplitMode == "original" || options.SplitMode == "both")
        {
            var zip = CreateZip("original", ts, outputDir, ymlDate, shopChildren, categories, categoriesById,
                roots, rootBranches, rootOffersRaw, orphanOffersRaw, offersPerRoot, options, paramsCoveredAtMap, out priceEmptyInResult);
            zipFileNames.Add(zip);
        }
        if (options.SplitMode == "optimized" || options.SplitMode == "both")
        {
            // both + BothWithPatch:false -> optimized; both + BothWithPatch:true -> optimized_patched
            var secondMode = options.SplitMode == "both"
                ? (options.BothWithPatch ? "optimized_patched" : "optimized")
                : "optimized";

            var zip = CreateZip(secondMode, ts, outputDir, ymlDate, shopChildren, categories, categoriesById,
                roots, rootBranches, rootOffersRaw, orphanOffersRaw, offersPerRoot, options, paramsCoveredAtMap, out priceEmptyInResult);
            zipFileNames.Add(zip);
        }
        else if (options.SplitMode == "optimized_patched")
        {
            var zip = CreateZip("optimized_patched", ts, outputDir, ymlDate, shopChildren, categories, categoriesById,
                roots, rootBranches, rootOffersRaw, orphanOffersRaw, offersPerRoot, options, paramsCoveredAtMap, out priceEmptyInResult);
            zipFileNames.Add(zip);
        }

        var result = new SplitResult
        {
            OrphanOffers = orphans,
            OrphansFileCreated = orphans > 0,
            OffersWithEmptyPriceInResult = priceEmptyInResult,
            SplitMode = options.SplitMode,
            ZipFileNames = zipFileNames
        };

        foreach (var rootId in roots)
        {
            if (offersPerRoot.GetValueOrDefault(rootId) == 0)
            {
                result.EmptyRootCategories.Add(new EmptyRootCategory(
                    rootId, categoriesById[rootId].Name, rootBranches[rootId].Count - 1));
                continue;
            }
            result.Files.Add(new SplitFileReport
            {
                FileName = $"{rootId}_{Translit.ToFilenamePart(categoriesById[rootId].Name)}.xml",
                RootCategoryId = rootId,
                RootCategoryName = categoriesById[rootId].Name,
                ChildCategoryCount = rootBranches[rootId].Count - 1,
                OfferCount = rootOffersRaw[rootId].Count,
                ParamsCoveredAt = paramsCoveredAtMap[rootId]
            });
        }

        return result;
    }

    private static string CreateZip(
        string mode,
        string timestamp,
        string outputDir,
        string? ymlDate,
        List<string> shopChildren,
        List<CategoryInfo> categories,
        Dictionary<int, CategoryInfo> categoriesById,
        List<int> roots,
        Dictionary<int, HashSet<int>> rootBranches,
        Dictionary<int, List<string>> rootOffersRaw,
        List<string> orphanOffersRaw,
        Dictionary<int, int> offersPerRoot,
        SplitOptions options,
        Dictionary<int, int> paramsCoveredAtMap,
        out int priceEmptyInResult)
    {
        priceEmptyInResult = 0;
        bool applyPatches = (mode == "optimized_patched");
        bool isOptimized = (mode == "optimized" || mode == "optimized_patched");

        HashSet<string>? excludedNorm = applyPatches
            ? new HashSet<string>(options.ExcludedParams.Select(NormalizeParamName), StringComparer.Ordinal)
            : null;

        var zipName = $"foxweld_split_{mode}_{timestamp}.zip";
        var zipPath = Path.Combine(outputDir, zipName);

        bool hasDefaultPrice = !string.IsNullOrWhiteSpace(options.DefaultPrice);
        bool hasDefaultQty = !string.IsNullOrWhiteSpace(options.DefaultQuantity);
        bool hasQtyTag = !string.IsNullOrWhiteSpace(options.QuantityTag);

        using (var zipStream = File.Create(zipPath))
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
        {
            foreach (var rootId in roots)
            {
                if (offersPerRoot.GetValueOrDefault(rootId) == 0) continue;

                var cat = categoriesById[rootId];
                var baseName = $"{rootId}_{Translit.ToFilenamePart(cat.Name)}";
                var fileName = $"{baseName}.xml";

                var entry = archive.CreateEntry(fileName, CompressionLevel.Optimal);
                using (var entryStream = entry.Open())
                using (var writer = XmlWriter.Create(entryStream, FileWriterSettings()))
                {
                    WriteHeader(writer, ymlDate, shopChildren, categories, rootBranches[rootId]);

                    var offersList = rootOffersRaw[rootId];

                    if (applyPatches)
                    {
                        offersList = offersList
                            .Select(r => PatchOfferElement(r, excludedNorm!))
                            .ToList();
                    }

                    if (isOptimized)
                    {
                        var optResult = OptimizeOffersOrder(offersList);
                        offersList = optResult.SortedOffers;
                        paramsCoveredAtMap[rootId] = optResult.ParamsCoveredAt;
                    }

                    foreach (var raw in offersList)
                    {
                        var el = XElement.Parse(raw);
                        var hasExistingQty = el.Element("count") != null || el.Element("quantity") != null || el.Element("stock") != null;
                        var priceEl = el.Element("price");
                        var priceEmpty = priceEl == null || string.IsNullOrWhiteSpace(priceEl.Value);
                        if (priceEmpty && !hasDefaultPrice) priceEmptyInResult++;

                        using (var srOffer = new StringReader(raw))
                        using (var offerReader = XmlReader.Create(srOffer, ReaderSettings()))
                        {
                            offerReader.MoveToContent();
                            WriteOfferStreaming(writer, offerReader, options, applyPatches, excludedNorm,
                                hasExistingQty, hasDefaultPrice, hasDefaultQty, hasQtyTag);
                        }
                    }

                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                }
            }

            if (orphanOffersRaw.Count > 0)
            {
                var entry = archive.CreateEntry("_orphans.xml", CompressionLevel.Optimal);
                using (var entryStream = entry.Open())
                using (var writer = XmlWriter.Create(entryStream, FileWriterSettings()))
                {
                    var allIds = new HashSet<int>(categoriesById.Keys);
                    WriteHeader(writer, ymlDate, shopChildren, categories, allIds);

                    foreach (var raw in orphanOffersRaw)
                    {
                        var el = XElement.Parse(raw);
                        var hasExistingQty = el.Element("count") != null || el.Element("quantity") != null || el.Element("stock") != null;
                        var priceEl = el.Element("price");
                        var priceEmpty = priceEl == null || string.IsNullOrWhiteSpace(priceEl.Value);
                        if (priceEmpty && !hasDefaultPrice) priceEmptyInResult++;

                        using (var srOffer = new StringReader(raw))
                        using (var offerReader = XmlReader.Create(srOffer, ReaderSettings()))
                        {
                            offerReader.MoveToContent();
                            WriteOfferStreaming(writer, offerReader, options, applyPatches, excludedNorm,
                                hasExistingQty, hasDefaultPrice, hasDefaultQty, hasQtyTag);
                        }
                    }

                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                    writer.WriteRaw("\n");
                    writer.WriteEndElement();
                }
            }
        }
        return zipName;
    }

    private static string PatchOfferElement(string rawXml, HashSet<string> excludedNorm)
    {
        XElement el;
        try
        {
            el = XElement.Parse(rawXml, LoadOptions.PreserveWhitespace);
        }
        catch
        {
            return rawXml;
        }

        var seen = new HashSet<(string Name, string Value)>();
        var toRemove = new List<XElement>();

        foreach (var p in el.Elements("param").ToList())
        {
            if (p.HasElements) { toRemove.Add(p); continue; }
            var nameAttr = p.Attribute("name");
            if (nameAttr == null) continue;

            var normName = NormalizeParamName(nameAttr.Value);
            var normValue = NormalizeParamValue(p.Value);

            if (excludedNorm.Contains(normName)) { toRemove.Add(p); continue; }
            if (!seen.Add((normName, normValue))) { toRemove.Add(p); continue; }

            nameAttr.Value = normName;
            p.Value = normValue;
        }

        foreach (var r in toRemove)
        {
            var prev = r.PreviousNode;
            if (prev is XText prevText && string.IsNullOrWhiteSpace(prevText.Value))
                prevText.Remove();
            r.Remove();
        }

        var sb = new StringBuilder();
        using (var xw = XmlWriter.Create(sb, new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            Indent = false,
            NewLineHandling = NewLineHandling.None,
            CheckCharacters = false,
            CloseOutput = false
        }))
        {
            el.Save(xw);
        }
        return sb.ToString();
    }

    private static (List<string> SortedOffers, int ParamsCoveredAt) OptimizeOffersOrder(List<string> offers)
    {
        if (offers.Count == 0) return (offers, 0);

        var parsedOffers = new List<(string Raw, HashSet<string> Params)>();
        var uncovered = new HashSet<string>();

        foreach (var raw in offers)
        {
            var el = XElement.Parse(raw);
            var pSet = new HashSet<string>();
            foreach (var p in el.Elements("param"))
            {
                var pName = p.Attribute("name")?.Value;
                if (!string.IsNullOrEmpty(pName))
                {
                    pSet.Add(pName);
                    uncovered.Add(pName);
                }
            }
            parsedOffers.Add((raw, pSet));
        }

        var sorted = new List<string>();
        var used = new bool[parsedOffers.Count];

        while (uncovered.Count > 0)
        {
            int bestIdx = -1;
            int maxGain = -1;

            for (int i = 0; i < parsedOffers.Count; i++)
            {
                if (used[i]) continue;

                int gain = 0;
                foreach (var p in parsedOffers[i].Params)
                {
                    if (uncovered.Contains(p)) gain++;
                }

                if (gain > maxGain)
                {
                    maxGain = gain;
                    bestIdx = i;
                }

                if (maxGain == uncovered.Count) break;
            }

            if (bestIdx == -1 || maxGain == 0) break;

            used[bestIdx] = true;
            sorted.Add(parsedOffers[bestIdx].Raw);

            foreach (var p in parsedOffers[bestIdx].Params)
            {
                uncovered.Remove(p);
            }
        }

        int coveredAt = sorted.Count;

        for (int i = 0; i < parsedOffers.Count; i++)
        {
            if (!used[i])
            {
                sorted.Add(parsedOffers[i].Raw);
            }
        }

        return (sorted, coveredAt);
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

    private static void FlushPending(XmlWriter writer, StringBuilder pending)
    {
        if (pending.Length > 0)
        {
            writer.WriteWhitespace(pending.ToString());
            pending.Clear();
        }
    }

    private static void WriteOfferStreaming(
        XmlWriter writer, XmlReader reader, SplitOptions options,
        bool applyPatches, HashSet<string>? excludedNorm,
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

        StringBuilder? pendingWs = applyPatches ? new StringBuilder() : null;
        HashSet<(string, string)>? seenParams = applyPatches ? new HashSet<(string, string)>() : null;

        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "offer") break;

            if (reader.NodeType == XmlNodeType.Element)
            {
                var name = reader.LocalName;

                if (name == "param" && applyPatches)
                {
                    pendingWs!.Clear();

                    var rawName = reader.GetAttribute("name") ?? "";
                    string content;
                    try
                    {
                        content = reader.ReadElementContentAsString();
                    }
                    catch (XmlException)
                    {
                        try { reader.Skip(); } catch { }
                        continue;
                    }

                    var normName = NormalizeParamName(rawName);
                    var normValue = NormalizeParamValue(content);

                    if (excludedNorm!.Contains(normName)) continue;
                    if (!seenParams!.Add((normName, normValue))) continue;

                    writer.WriteRaw("\n   ");
                    writer.WriteStartElement("param");
                    writer.WriteAttributeString("name", normName);
                    writer.WriteString(normValue);
                    writer.WriteEndElement();
                    continue;
                }

                if (applyPatches) FlushPending(writer, pendingWs!);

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

            if (applyPatches)
            {
                if (reader.NodeType == XmlNodeType.Whitespace || reader.NodeType == XmlNodeType.SignificantWhitespace)
                {
                    pendingWs!.Append(reader.Value);
                    reader.Read();
                    continue;
                }
                FlushPending(writer, pendingWs!);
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

        if (applyPatches) FlushPending(writer, pendingWs!);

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