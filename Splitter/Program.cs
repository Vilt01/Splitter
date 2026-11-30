using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Splitter;
using Splitter.Services;
using System.Text;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.MaxRequestBodySize = 2L * 1024 * 1024 * 1024;
    o.Limits.MinRequestBodyDataRate = null;
    o.Limits.MinResponseDataRate = null;
});

builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 2L * 1024 * 1024 * 1024;
    o.ValueLengthLimit = int.MaxValue;
    o.MultipartHeadersLengthLimit = int.MaxValue;
});

var tempRoot = Path.Combine(Path.GetTempPath(), "yml-splitter");
builder.Services.AddSingleton(new TempStorage(tempRoot));
builder.Services.AddHostedService<TempCleanupService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/api/upload", async ([FromForm] IFormFile? file, [FromForm] string? encoding, TempStorage storage) =>
{
    if (file == null || file.Length == 0)
        return Results.BadRequest(new { error = "Файл не получен" });

    var sessionId = Guid.NewGuid().ToString("N");
    var dir = storage.GetSessionDir(sessionId);
    var inputPath = Path.Combine(dir, "input.xml");

    await using (var fs = File.Create(inputPath))
        await file.CopyToAsync(fs);

    Encoding enc;
    try
    {
        enc = (encoding ?? "auto").ToLowerInvariant() switch
        {
            "utf-8" => new UTF8Encoding(false),
            "windows-1251" => Encoding.GetEncoding(1251),
            _ => Service.DetectEncoding(inputPath)
        };
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = $"Ошибка кодировки: {ex.Message}" });
    }

    try
    {
        // Третий аргумент dir — для записи memory.json (память по файлу)
        var result = Service.Analyze(inputPath, enc, dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "encoding.txt"), enc.WebName);
        return Results.Json(new { sessionId, encoding = enc.WebName, analysis = result });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
}).DisableAntiforgery();

app.MapPost("/api/split", (SplitRequest req, TempStorage storage) =>
{
    if (string.IsNullOrEmpty(req.SessionId) || req.SessionId.Contains("..") || req.SessionId.Contains('/') || req.SessionId.Contains('\\'))
        return Results.BadRequest(new { error = "Некорректный sessionId" });

    var validModes = new[] { "original", "optimized", "optimized_patched", "both" };
    var mode = (req.SplitMode ?? "").Trim();
    if (!validModes.Contains(mode))
        return Results.BadRequest(new { error = "Некорректный splitMode. Допустимо: original, optimized, optimized_patched, both" });

    var dir = Path.Combine(storage.Root, req.SessionId);
    var inputPath = Path.Combine(dir, "input.xml");
    if (!File.Exists(inputPath))
        return Results.BadRequest(new { error = "Сессия не найдена или истекла" });

    Encoding enc = new UTF8Encoding(false);
    var encFile = Path.Combine(dir, "encoding.txt");
    if (File.Exists(encFile))
    {
        var encName = File.ReadAllText(encFile).Trim();
        if (encName == "windows-1251") enc = Encoding.GetEncoding(1251);
    }

    try
    {
        var result = Service.Split(inputPath, dir, enc, new SplitOptions
        {
            DefaultPrice = string.IsNullOrWhiteSpace(req.DefaultPrice) ? null : req.DefaultPrice.Trim(),
            DefaultQuantity = string.IsNullOrWhiteSpace(req.DefaultQuantity) ? null : req.DefaultQuantity.Trim(),
            QuantityTag = string.IsNullOrWhiteSpace(req.QuantityTag) ? null : req.QuantityTag.Trim(),
            SplitMode = mode,
            ExcludedParams = req.ExcludedParams ?? new List<string>(),
            BothWithPatch = req.BothWithPatch
        });
        return Results.Json(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/download/{sessionId}/{fileName}", (string sessionId, string fileName, TempStorage storage) =>
{
    if (string.IsNullOrEmpty(sessionId) || sessionId.Contains("..") || sessionId.Contains('/') || sessionId.Contains('\\'))
        return Results.BadRequest();

    if (string.IsNullOrEmpty(fileName) || fileName.Contains("..") || fileName.Contains('/') || fileName.Contains('\\'))
        return Results.BadRequest();

    var dir = Path.Combine(storage.Root, sessionId);
    if (!Directory.Exists(dir)) return Results.NotFound();

    var path = Path.Combine(dir, fileName);
    if (!System.IO.File.Exists(path)) return Results.NotFound();

    return Results.File(path, "application/zip", fileName);
});

app.Run();