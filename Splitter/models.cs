namespace Splitter;

public record CategoryInfo(int Id, string Name, int? ParentId);

public record RootCategoryInfo(int Id, string Name, int ChildCount, int OfferCount);
public record EmptyRootCategory(int Id, string Name, int ChildCount);
public record ArtifactInfo(string Type, string Before, string After, int OfferCount);

public class UniqueParamInfo
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public List<string> Examples { get; set; } = new();
}

public class AnalysisResult
{
    public int TotalOffers { get; set; }
    public int OffersWithEmptyPrice { get; set; }
    public int OffersWithMissingQuantity { get; set; }
    public int OffersWithMissingCategoryId { get; set; }
    public int OrphanOffers { get; set; }
    public int TotalCategories { get; set; }
    public int TotalRootCategories { get; set; }
    public List<RootCategoryInfo> RootCategories { get; set; } = new();
    public List<EmptyRootCategory> EmptyRootCategories { get; set; } = new();
    public List<UniqueParamInfo> UniqueParams { get; set; } = new();
    public List<ArtifactInfo> Artifacts { get; set; } = new();
}

public class SplitOptions
{
    public string? DefaultPrice { get; set; }
    public string? DefaultQuantity { get; set; }
    public string? QuantityTag { get; set; }
    public string SplitMode { get; set; } = "original";
    public List<string> ExcludedParams { get; set; } = new();
    public bool BothWithPatch { get; set; } = false;
}

public class SplitFileReport
{
    public string FileName { get; set; } = "";
    public int RootCategoryId { get; set; }
    public string RootCategoryName { get; set; } = "";
    public int ChildCategoryCount { get; set; }
    public int OfferCount { get; set; }
    public int ParamsCoveredAt { get; set; }
}

public class SplitResult
{
    public List<SplitFileReport> Files { get; set; } = new();
    public List<EmptyRootCategory> EmptyRootCategories { get; set; } = new();
    public int OrphanOffers { get; set; }
    public bool OrphansFileCreated { get; set; }
    public int OffersWithEmptyPriceInResult { get; set; }
    public List<string> ZipFileNames { get; set; } = new();
    public string SplitMode { get; set; } = "";
}

public record SplitRequest(
    string SessionId,
    string? DefaultPrice,
    string? DefaultQuantity,
    string? QuantityTag,
    string SplitMode,
    List<string>? ExcludedParams = null,
    bool BothWithPatch = false);