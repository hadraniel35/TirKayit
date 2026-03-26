using System.Globalization;
using System.IO.Compression;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.AccessDeniedPath = "/login";
        options.Cookie.Name = "tir-kayit-auth";
    });

builder.Services.AddAuthorization();
builder.Services.AddSingleton<AppStorage>();

var app = builder.Build();
var storage = app.Services.GetRequiredService<AppStorage>();
await storage.EnsureSeedDataAsync();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", (HttpContext context) =>
{
    return context.User.Identity?.IsAuthenticated == true
        ? Results.Redirect("/dashboard")
        : Results.Redirect("/login");
});

app.MapGet("/login", (HttpContext context) =>
{
    if (context.User.Identity?.IsAuthenticated == true)
    {
        return Results.Redirect("/dashboard");
    }

    var error = context.Request.Query["error"].ToString();
    return Results.Content(HtmlPages.Login(error), "text/html; charset=utf-8");
});

app.MapPost("/login", async (HttpContext context, AppStorage repo) =>
{
    var form = await context.Request.ReadFormAsync();
    var username = form["username"].ToString().Trim();
    var password = form["password"].ToString();

    var user = await repo.ValidateUserAsync(username, password);
    if (user is null)
    {
        return Results.Redirect("/login?error=Kullan%C4%B1c%C4%B1%20ad%C4%B1%20veya%20%C5%9Fifre%20hatal%C4%B1");
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id),
        new(ClaimTypes.Name, user.FullName),
        new("username", user.Username)
    };

    var principal = new ClaimsPrincipal(
        new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));

    await context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        principal,
        new AuthenticationProperties { IsPersistent = true });

    return Results.Redirect("/dashboard");
});

app.MapPost("/logout", [Authorize] async (HttpContext context) =>
{
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
});

app.MapGet("/dashboard", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var today = Dates.Today();
    var shipments = await repo.GetShipmentsByDateAsync(today);
    var username = context.User.FindFirstValue("username") ?? "";
    var fullName = context.User.Identity?.Name ?? username;
    var message = context.Request.Query["message"].ToString();
    return Results.Content(
        HtmlPages.Dashboard(fullName, username, today, shipments, message, AdminRules.IsAdmin(username)),
        "text/html; charset=utf-8");
});

app.MapGet("/dashboard/report", [Authorize] async (AppStorage repo) =>
{
    var today = Dates.Today();
    var shipments = await repo.GetShipmentsByDateAsync(today);
    var fileName = $"rapor-{today:yyyy-MM-dd}.xlsx";
    var content = XlsxReportBuilder.BuildReport(shipments);
    return Results.File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
});

app.MapGet("/history/report", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var dateText = context.Request.Query["date"].ToString();
    var selectedDate = Dates.Today();

    if (!string.IsNullOrWhiteSpace(dateText) &&
        DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
    {
        selectedDate = parsed;
    }

    var shipments = await repo.GetShipmentsByDateAsync(selectedDate);
    var content = XlsxReportBuilder.BuildReport(shipments);
    var fileName = $"arsiv-rapor-{selectedDate:yyyy-MM-dd}.xlsx";
    return Results.File(content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
});

app.MapPost("/shipments", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var form = await context.Request.ReadFormAsync();
    var today = Dates.Today();
    var currentUser = context.User.FindFirstValue("username") ?? "system";
    var sequenceNumber = await repo.GetNextSequenceNumberAsync(today);

    var shipment = new ShipmentRecord
    {
        Id = Guid.NewGuid().ToString("N"),
        WorkDate = today.ToString("yyyy-MM-dd"),
        SequenceNumber = sequenceNumber,
        TruckPlate = form["truckPlate"].ToString().Trim(),
        TrailerPlate = form["trailerPlate"].ToString().Trim(),
        DriverName = form["driverName"].ToString().Trim(),
        IdentityNumber = form["identityNumber"].ToString().Trim(),
        DriverPhone = form["driverPhone"].ToString().Trim(),
        DestinationAddress = form["destinationAddress"].ToString().Trim(),
        VehicleEmptyWeight = form["vehicleEmptyWeight"].ToString().Trim(),
        Notes = form["notes"].ToString().Trim(),
        Status = "",
        CreatedAt = Dates.Now().ToString("yyyy-MM-dd HH:mm:ss"),
        CreatedBy = currentUser
    };

    var missingFields = new[]
    {
        shipment.TruckPlate,
        shipment.TrailerPlate,
        shipment.DriverName,
        shipment.IdentityNumber,
        shipment.DriverPhone,
        shipment.DestinationAddress,
        shipment.VehicleEmptyWeight
    }.Any(string.IsNullOrWhiteSpace);

    if (missingFields)
    {
        return Results.Redirect("/dashboard?message=Zorunlu%20alanlari%20doldurun");
    }

    await repo.AddShipmentAsync(shipment);
    return Results.Redirect("/dashboard?message=Kay%C4%B1t%20eklendi");
});

app.MapPost("/shipments/{id}/delete", [Authorize] async (string id, HttpContext context, AppStorage repo) =>
{
    var shipment = await repo.GetShipmentByIdAsync(id);
    if (shipment is null)
    {
        return Results.Redirect("/dashboard?message=Kay%C4%B1t%20bulunamad%C4%B1");
    }

    var username = context.User.FindFirstValue("username") ?? "";
    if (!Permissions.CanManageShipment(username, shipment))
    {
        return Results.Redirect("/dashboard?message=Bu%20kayd%C4%B1%20silme%20yetkiniz%20yok");
    }

    await repo.DeleteShipmentAsync(id);
    return Results.Redirect(shipment.WorkDate == Dates.Today().ToString("yyyy-MM-dd")
        ? "/dashboard?message=Kay%C4%B1t%20silindi"
        : $"/history?date={shipment.WorkDate}&message=Kay%C4%B1t%20silindi");
});

app.MapGet("/shipments/{id}/edit", [Authorize] async (string id, HttpContext context, AppStorage repo) =>
{
    var shipment = await repo.GetShipmentByIdAsync(id);
    if (shipment is null)
    {
        return Results.Redirect("/dashboard?message=Kay%C4%B1t%20bulunamad%C4%B1");
    }

    var username = context.User.FindFirstValue("username") ?? "";
    if (!Permissions.CanManageShipment(username, shipment))
    {
        return Results.Redirect("/dashboard?message=Bu%20kayd%C4%B1%20d%C3%BCzenleme%20yetkiniz%20yok");
    }

    return Results.Content(
        HtmlPages.EditShipment(shipment, context.Request.Query["message"].ToString()),
        "text/html; charset=utf-8");
});

app.MapPost("/shipments/{id}/edit", [Authorize] async (string id, HttpContext context, AppStorage repo) =>
{
    var existing = await repo.GetShipmentByIdAsync(id);
    if (existing is null)
    {
        return Results.Redirect("/dashboard?message=Kay%C4%B1t%20bulunamad%C4%B1");
    }

    var username = context.User.FindFirstValue("username") ?? "";
    if (!Permissions.CanManageShipment(username, existing))
    {
        return Results.Redirect("/dashboard?message=Bu%20kayd%C4%B1%20d%C3%BCzenleme%20yetkiniz%20yok");
    }

    var form = await context.Request.ReadFormAsync();
    var updated = existing with
    {
        TruckPlate = form["truckPlate"].ToString().Trim(),
        TrailerPlate = form["trailerPlate"].ToString().Trim(),
        DriverName = form["driverName"].ToString().Trim(),
        IdentityNumber = form["identityNumber"].ToString().Trim(),
        DriverPhone = form["driverPhone"].ToString().Trim(),
        DestinationAddress = form["destinationAddress"].ToString().Trim(),
        VehicleEmptyWeight = form["vehicleEmptyWeight"].ToString().Trim(),
        Notes = form["notes"].ToString().Trim()
    };

    var missingFields = new[]
    {
        updated.TruckPlate,
        updated.TrailerPlate,
        updated.DriverName,
        updated.IdentityNumber,
        updated.DriverPhone,
        updated.DestinationAddress,
        updated.VehicleEmptyWeight
    }.Any(string.IsNullOrWhiteSpace);

    if (missingFields)
    {
        return Results.Redirect($"/shipments/{id}/edit?message=Zorunlu%20alanlari%20doldurun");
    }

    await repo.UpdateShipmentAsync(updated);
    return Results.Redirect(updated.WorkDate == Dates.Today().ToString("yyyy-MM-dd")
        ? "/dashboard?message=Kay%C4%B1t%20g%C3%BCncellendi"
        : $"/history?date={updated.WorkDate}&message=Kay%C4%B1t%20g%C3%BCncellendi");
});

app.MapPost("/shipments/{id}/status", [Authorize] async (string id, HttpContext context, AppStorage repo) =>
{
    var shipment = await repo.GetShipmentByIdAsync(id);
    if (shipment is null)
    {
        return Results.Redirect("/dashboard?message=Kay%C4%B1t%20bulunamad%C4%B1");
    }

    var username = context.User.FindFirstValue("username") ?? "";
    if (!Permissions.CanManageShipment(username, shipment))
    {
        return Results.Redirect("/dashboard?message=Bu%20kayd%C4%B1%20g%C3%BCncelleme%20yetkiniz%20yok");
    }

    var form = await context.Request.ReadFormAsync();
    var status = form["status"].ToString();
    if (!ShipmentStatuses.IsValid(status))
    {
        return Results.Redirect("/dashboard?message=Ge%C3%A7ersiz%20durum");
    }

    await repo.UpdateShipmentAsync(shipment with { Status = status });
    return Results.Redirect("/dashboard?message=Durum%20g%C3%BCncellendi");
});

app.MapGet("/history", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var dateText = context.Request.Query["date"].ToString();
    var selectedDate = Dates.Today();

    if (!string.IsNullOrWhiteSpace(dateText) &&
        DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
    {
        selectedDate = parsed;
    }

    var shipments = await repo.GetShipmentsByDateAsync(selectedDate);
    var dates = await repo.GetAvailableDatesAsync();
    var username = context.User.FindFirstValue("username") ?? "";
    var message = context.Request.Query["message"].ToString();
    return Results.Content(
        HtmlPages.History(selectedDate, dates, shipments, AdminRules.IsAdmin(username), message),
        "text/html; charset=utf-8");
});

app.MapGet("/users", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var currentUsername = context.User.FindFirstValue("username") ?? "";
    if (!AdminRules.IsAdmin(currentUsername))
    {
        return Results.Redirect("/dashboard?message=Bu%20alan%C4%B1%20sadece%20admin%20g%C3%B6rebilir");
    }

    var users = await repo.GetUsersAsync();
    var message = context.Request.Query["message"].ToString();
    return Results.Content(HtmlPages.Users(users, message), "text/html; charset=utf-8");
});

app.MapPost("/users", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var currentUsername = context.User.FindFirstValue("username") ?? "";
    if (!AdminRules.IsAdmin(currentUsername))
    {
        return Results.Redirect("/dashboard?message=Kullan%C4%B1c%C4%B1%20a%C3%A7ma%20yetkiniz%20yok");
    }

    var form = await context.Request.ReadFormAsync();
    var fullName = form["fullName"].ToString().Trim();
    var username = form["username"].ToString().Trim();
    var password = form["password"].ToString();

    if (string.IsNullOrWhiteSpace(fullName) ||
        string.IsNullOrWhiteSpace(username) ||
        string.IsNullOrWhiteSpace(password))
    {
        return Results.Redirect("/users?message=T%C3%BCm%20alanlar%C4%B1%20doldurun");
    }

    var result = await repo.AddUserAsync(fullName, username, password);
    return result
        ? Results.Redirect("/users?message=Kullan%C4%B1c%C4%B1%20eklendi")
        : Results.Redirect("/users?message=Bu%20kullan%C4%B1c%C4%B1%20ad%C4%B1%20zaten%20var");
});

app.MapPost("/users/{username}/delete", [Authorize] async (string username, HttpContext context, AppStorage repo) =>
{
    var currentUsername = context.User.FindFirstValue("username") ?? "";
    if (!AdminRules.IsAdmin(currentUsername))
    {
        return Results.Redirect("/dashboard?message=Kullan%C4%B1c%C4%B1%20silme%20yetkiniz%20yok");
    }

    var deleted = await repo.DeleteUserAsync(username, currentUsername);
    return deleted
        ? Results.Redirect("/users?message=Kullan%C4%B1c%C4%B1%20silindi")
        : Results.Redirect("/users?message=Bu%20kullan%C4%B1c%C4%B1%20silinemez");
});

app.MapPost("/users/{username}/reset-password", [Authorize] async (string username, HttpContext context, AppStorage repo) =>
{
    var currentUsername = context.User.FindFirstValue("username") ?? "";
    if (!AdminRules.IsAdmin(currentUsername))
    {
        return Results.Redirect("/dashboard?message=Parola%20s%C4%B1f%C4%B1rlama%20yetkiniz%20yok");
    }

    var form = await context.Request.ReadFormAsync();
    var password = form["password"].ToString();
    if (string.IsNullOrWhiteSpace(password))
    {
        return Results.Redirect("/users?message=Yeni%20parola%20bo%C5%9F%20olamaz");
    }

    var updated = await repo.UpdateUserPasswordAsync(username, password);
    return updated
        ? Results.Redirect("/users?message=Parola%20g%C3%BCncellendi")
        : Results.Redirect("/users?message=Kullan%C4%B1c%C4%B1%20bulunamad%C4%B1");
});

app.MapGet("/account", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var username = context.User.FindFirstValue("username") ?? "";
    var user = await repo.GetUserByUsernameAsync(username);
    if (user is null)
    {
        return Results.Redirect("/dashboard?message=Kullan%C4%B1c%C4%B1%20bulunamad%C4%B1");
    }

    var message = context.Request.Query["message"].ToString();
    return Results.Content(HtmlPages.Account(user, message), "text/html; charset=utf-8");
});

app.MapPost("/account/password", [Authorize] async (HttpContext context, AppStorage repo) =>
{
    var username = context.User.FindFirstValue("username") ?? "";
    var form = await context.Request.ReadFormAsync();
    var password = form["password"].ToString();

    if (string.IsNullOrWhiteSpace(password))
    {
        return Results.Redirect("/account?message=%C5%9Eifre%20bo%C5%9F%20b%C4%B1rak%C4%B1lamaz");
    }

    var updated = await repo.UpdateUserPasswordAsync(username, password);
    return updated
        ? Results.Redirect("/account?message=%C5%9Eifre%20g%C3%BCncellendi")
        : Results.Redirect("/account?message=Kullan%C4%B1c%C4%B1%20bulunamad%C4%B1");
});

app.Run("http://0.0.0.0:5078");

static class AdminRules
{
    public static bool IsAdmin(string username) =>
        username.Equals("admin", StringComparison.OrdinalIgnoreCase);
}

static class Permissions
{
    public static bool CanManageShipment(string username, ShipmentRecord shipment)
    {
        var todayText = Dates.Today().ToString("yyyy-MM-dd");
        return shipment.WorkDate == todayText || AdminRules.IsAdmin(username);
    }
}

static class ShipmentStatuses
{
    public const string Called = "Çağrıldı";
    public const string Loading = "Yüklemede";
    public const string Exited = "Çıkış Yaptı";
    public const string NotArrived = "Gelmedi";

    public static bool IsValid(string status) =>
        status is Called or Loading or Exited or NotArrived;
}

static class XlsxReportBuilder
{
    public static byte[] BuildReport(List<ShipmentRecord> shipments)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            WriteEntry(archive, "[Content_Types].xml", ContentTypes);
            WriteEntry(archive, "_rels/.rels", RootRels);
            WriteEntry(archive, "docProps/app.xml", AppXml);
            WriteEntry(archive, "docProps/core.xml", CoreXml);
            WriteEntry(archive, "xl/workbook.xml", WorkbookXml);
            WriteEntry(archive, "xl/_rels/workbook.xml.rels", WorkbookRelsXml);
            WriteEntry(archive, "xl/styles.xml", StylesXml);
            WriteEntry(archive, "xl/worksheets/sheet1.xml", BuildWorksheetXml(shipments));
        }

        return stream.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string BuildWorksheetXml(List<ShipmentRecord> shipments)
    {
        var rows = new StringBuilder();
        rows.Append("<row r=\"1\" spans=\"1:3\" x14ac:dyDescent=\"0.3\">");
        rows.Append(HeaderCell("A1", "Plaka"));
        rows.Append(HeaderCell("B1", "Adres"));
        rows.Append(HeaderCell("C1", "Araç Boşu"));
        rows.Append("</row>");

        for (var i = 0; i < shipments.Count; i++)
        {
            var rowNumber = i + 2;
            var shipment = shipments[i];
            rows.Append($"<row r=\"{rowNumber}\" spans=\"1:3\" x14ac:dyDescent=\"0.3\">");
            rows.Append(TextCell($"A{rowNumber}", shipment.TruckPlate));
            rows.Append(TextCell($"B{rowNumber}", shipment.DestinationAddress));
            rows.Append(TextCell($"C{rowNumber}", shipment.VehicleEmptyWeight));
            rows.Append("</row>");
        }

        var lastRow = Math.Max(1, shipments.Count + 1);
        return $$"""
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006" mc:Ignorable="x14ac xr xr2 xr3" xmlns:x14ac="http://schemas.microsoft.com/office/spreadsheetml/2009/9/ac" xmlns:xr="http://schemas.microsoft.com/office/spreadsheetml/2014/revision" xmlns:xr2="http://schemas.microsoft.com/office/spreadsheetml/2015/revision2" xmlns:xr3="http://schemas.microsoft.com/office/spreadsheetml/2016/revision3">
  <dimension ref="A1:C{{lastRow}}"/>
  <sheetViews>
    <sheetView workbookViewId="0">
      <selection sqref="A1:C{{lastRow}}"/>
    </sheetView>
  </sheetViews>
  <sheetFormatPr defaultRowHeight="14.4" x14ac:dyDescent="0.3"/>
  <cols>
    <col min="1" max="1" width="16" customWidth="1"/>
    <col min="2" max="2" width="45" customWidth="1"/>
    <col min="3" max="3" width="14" customWidth="1"/>
  </cols>
  <sheetData>
    {{rows}}
  </sheetData>
  <pageMargins left="0.7" right="0.7" top="0.75" bottom="0.75" header="0.3" footer="0.3"/>
</worksheet>
""";
    }

    private static string HeaderCell(string reference, string text) =>
        $"""<c r="{reference}" s="1" t="inlineStr"><is><t>{Xml(text)}</t></is></c>""";

    private static string TextCell(string reference, string text) =>
        $"""<c r="{reference}" s="1" t="inlineStr"><is><t>{Xml(text)}</t></is></c>""";

    private static string Xml(string? text) => System.Security.SecurityElement.Escape(text ?? "") ?? "";

    private const string ContentTypes = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Default Extension="xml" ContentType="application/xml"/>
  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
  <Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/>
  <Override PartName="/docProps/app.xml" ContentType="application/vnd.openxmlformats-officedocument.extended-properties+xml"/>
</Types>
""";

    private const string RootRels = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/>
  <Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties" Target="docProps/app.xml"/>
</Relationships>
""";

    private const string AppXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Properties xmlns="http://schemas.openxmlformats.org/officeDocument/2006/extended-properties" xmlns:vt="http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes">
  <Application>Microsoft Excel</Application>
</Properties>
""";

    private const string CoreXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:dcmitype="http://purl.org/dc/dcmitype/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <dc:creator>Codex</dc:creator>
  <cp:lastModifiedBy>Codex</cp:lastModifiedBy>
</cp:coreProperties>
""";

    private const string WorkbookXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
  <sheets>
    <sheet name="Rapor" sheetId="1" r:id="rId1"/>
  </sheets>
</workbook>
""";

    private const string WorkbookRelsXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
</Relationships>
""";

    private const string StylesXml = """
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
  <fonts count="1">
    <font>
      <sz val="11"/>
      <color theme="1"/>
      <name val="Calibri"/>
      <family val="2"/>
      <charset val="162"/>
      <scheme val="minor"/>
    </font>
  </fonts>
  <fills count="2">
    <fill><patternFill patternType="none"/></fill>
    <fill><patternFill patternType="gray125"/></fill>
  </fills>
  <borders count="2">
    <border><left/><right/><top/><bottom/><diagonal/></border>
    <border>
      <left style="thin"><color indexed="64"/></left>
      <right style="thin"><color indexed="64"/></right>
      <top style="thin"><color indexed="64"/></top>
      <bottom style="thin"><color indexed="64"/></bottom>
      <diagonal/>
    </border>
  </borders>
  <cellStyleXfs count="1">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0"/>
  </cellStyleXfs>
  <cellXfs count="2">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
    <xf numFmtId="0" fontId="0" fillId="0" borderId="1" xfId="0" applyBorder="1"/>
  </cellXfs>
  <cellStyles count="1">
    <cellStyle name="Normal" xfId="0" builtinId="0"/>
  </cellStyles>
</styleSheet>
""";
}

static class Dates
{
    private static readonly TimeZoneInfo Zone = ResolveZone();

    public static DateTime Now() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime;

    public static DateOnly Today() => DateOnly.FromDateTime(Now());

    private static TimeZoneInfo ResolveZone()
    {
        var ids = new[] { "Turkey Standard Time", "Europe/Istanbul" };
        foreach (var id in ids)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch
            {
            }
        }

        return TimeZoneInfo.Local;
    }
}

sealed class AppStorage
{
    private readonly string _usersPath;
    private readonly string _shipmentsPath;
    private readonly JsonSerializerOptions _jsonOptions = new() { WriteIndented = true };
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AppStorage(IWebHostEnvironment env)
    {
        var dataDir = Path.Combine(env.ContentRootPath, "Data");
        Directory.CreateDirectory(dataDir);
        _usersPath = Path.Combine(dataDir, "users.json");
        _shipmentsPath = Path.Combine(dataDir, "shipments.json");
    }

    public async Task EnsureSeedDataAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var users = File.Exists(_usersPath)
                ? await ReadAsync<AppUser>(_usersPath)
                : new List<AppUser>();

            if (users.Count == 0)
            {
                var admin = AppUser.Create("admin", "Admin.123!", "Yonetici");
                users = new List<AppUser> { admin };
                await WriteAsync(_usersPath, users);
            }

            if (!File.Exists(_shipmentsPath))
            {
                await WriteAsync(_shipmentsPath, new List<ShipmentRecord>());
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<List<AppUser>> GetUsersAsync()
    {
        await _lock.WaitAsync();
        try
        {
            return await ReadAsync<AppUser>(_usersPath);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppUser?> GetUserByUsernameAsync(string username)
    {
        await _lock.WaitAsync();
        try
        {
            var users = await ReadAsync<AppUser>(_usersPath);
            return users.FirstOrDefault(user =>
                user.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<AppUser?> ValidateUserAsync(string username, string password)
    {
        var users = await GetUsersAsync();
        return users.FirstOrDefault(user =>
            user.Username.Equals(username, StringComparison.OrdinalIgnoreCase) &&
            PasswordHasher.Verify(password, user.PasswordHash));
    }

    public async Task<bool> AddUserAsync(string fullName, string username, string password)
    {
        await _lock.WaitAsync();
        try
        {
            var users = await ReadAsync<AppUser>(_usersPath);
            var exists = users.Any(user => user.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                return false;
            }

            users.Add(AppUser.Create(username, password, fullName));
            await WriteAsync(_usersPath, users);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> UpdateUserPasswordAsync(string username, string password)
    {
        await _lock.WaitAsync();
        try
        {
            var users = await ReadAsync<AppUser>(_usersPath);
            var index = users.FindIndex(user => user.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            users[index] = users[index] with { PasswordHash = PasswordHasher.Hash(password) };
            await WriteAsync(_usersPath, users);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> DeleteUserAsync(string username, string currentUsername)
    {
        await _lock.WaitAsync();
        try
        {
            if (username.Equals("admin", StringComparison.OrdinalIgnoreCase) ||
                username.Equals(currentUsername, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var users = await ReadAsync<AppUser>(_usersPath);
            var removed = users.RemoveAll(user => user.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            await WriteAsync(_usersPath, users);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<List<ShipmentRecord>> GetShipmentsByDateAsync(DateOnly date)
    {
        await _lock.WaitAsync();
        try
        {
            var dateText = date.ToString("yyyy-MM-dd");
            var all = await ReadAsync<ShipmentRecord>(_shipmentsPath);
            return all
                .Where(x => x.WorkDate == dateText)
                .OrderBy(x => x.SequenceNumber == 0 ? int.MaxValue : x.SequenceNumber)
                .ThenBy(x => x.CreatedAt)
                .ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<int> GetNextSequenceNumberAsync(DateOnly date)
    {
        await _lock.WaitAsync();
        try
        {
            var dateText = date.ToString("yyyy-MM-dd");
            var all = await ReadAsync<ShipmentRecord>(_shipmentsPath);
            var max = all
                .Where(x => x.WorkDate == dateText)
                .Select(x => x.SequenceNumber)
                .DefaultIfEmpty(0)
                .Max();

            return max + 1;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<List<DateOnly>> GetAvailableDatesAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync<ShipmentRecord>(_shipmentsPath);
            return all
                .Select(x => DateOnly.ParseExact(x.WorkDate, "yyyy-MM-dd", CultureInfo.InvariantCulture))
                .Distinct()
                .OrderByDescending(x => x)
                .ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task AddShipmentAsync(ShipmentRecord shipment)
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync<ShipmentRecord>(_shipmentsPath);
            all.Add(shipment);
            await WriteAsync(_shipmentsPath, all);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<ShipmentRecord?> GetShipmentByIdAsync(string id)
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync<ShipmentRecord>(_shipmentsPath);
            return all.FirstOrDefault(x => x.Id == id);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task UpdateShipmentAsync(ShipmentRecord updated)
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync<ShipmentRecord>(_shipmentsPath);
            var index = all.FindIndex(x => x.Id == updated.Id);
            if (index >= 0)
            {
                all[index] = updated;
                await WriteAsync(_shipmentsPath, all);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task DeleteShipmentAsync(string id)
    {
        await _lock.WaitAsync();
        try
        {
            var all = await ReadAsync<ShipmentRecord>(_shipmentsPath);
            all.RemoveAll(x => x.Id == id);
            await WriteAsync(_shipmentsPath, all);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<List<T>> ReadAsync<T>(string path)
    {
        if (!File.Exists(path))
        {
            return new List<T>();
        }

        await using var stream = File.OpenRead(path);
        var data = await JsonSerializer.DeserializeAsync<List<T>>(stream, _jsonOptions);
        return data ?? new List<T>();
    }

    private async Task WriteAsync<T>(string path, List<T> items)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, items, _jsonOptions);
    }
}

sealed record class AppUser
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Username { get; init; } = "";
    public string FullName { get; init; } = "";
    public string PasswordHash { get; init; } = "";

    public static AppUser Create(string username, string password, string fullName)
    {
        return new AppUser
        {
            Username = username,
            FullName = fullName,
            PasswordHash = PasswordHasher.Hash(password)
        };
    }
}

sealed record class ShipmentRecord
{
    public string Id { get; init; } = "";
    public string WorkDate { get; init; } = "";
    public int SequenceNumber { get; init; }
    public string TruckPlate { get; init; } = "";
    public string TrailerPlate { get; init; } = "";
    public string DriverName { get; init; } = "";
    public string IdentityNumber { get; init; } = "";
    public string DriverPhone { get; init; } = "";
    public string DestinationAddress { get; init; } = "";
    public string VehicleEmptyWeight { get; init; } = "";
    public string Notes { get; init; } = "";
    public string Status { get; init; } = "";
    public string CreatedAt { get; init; } = "";
    public string CreatedBy { get; init; } = "";
}

static class PasswordHasher
{
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('.');
        if (parts.Length != 2)
        {
            return false;
        }

        var salt = Convert.FromBase64String(parts[0]);
        var expected = Convert.FromBase64String(parts[1]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}

static class HtmlPages
{
    public static string Login(string error)
    {
        var message = string.IsNullOrWhiteSpace(error)
            ? ""
            : $"<div class='alert'>{System.Net.WebUtility.HtmlEncode(error)}</div>";

        return $$"""
<!DOCTYPE html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Tir Kayit Sistemi</title>
  <style>{{Css}}</style>
</head>
<body class="login-body">
  <main class="login-card">
    <h1>Tir Kayit Sistemi</h1>
    <p>Sevkiyat tırlarını günlük olarak kaydedin.</p>
    {{message}}
    <form method="post" action="/login" class="stack">
      <label>Kullanıcı Adı
        <input name="username" autocomplete="username" required />
      </label>
      <label>Şifre
        <input type="password" name="password" autocomplete="current-password" required />
      </label>
      <button type="submit">Giriş Yap</button>
    </form>
  </main>
</body>
</html>
""";
    }

    public static string Dashboard(string fullName, string username, DateOnly today, List<ShipmentRecord> shipments, string message, bool isAdmin)
    {
        var usersLink = isAdmin ? "<a href='/users'>Kullanıcılar</a>" : "";
        static string RowClass(string status) => status switch
        {
            ShipmentStatuses.Called => "row-yellow",
            ShipmentStatuses.Loading => "row-blue",
            ShipmentStatuses.Exited => "row-green",
            ShipmentStatuses.NotArrived => "row-red",
            _ => ""
        };

        static string StatusButton(string id, string currentStatus, string targetStatus, string cssClass, string label)
        {
            var activeClass = currentStatus == targetStatus ? " active-status" : "";
            return $$"""
<form method="post" action="/shipments/{{id}}/status">
  <input type="hidden" name="status" value="{{targetStatus}}" />
  <button class="status-btn {{cssClass}}{{activeClass}}" type="submit">{{label}}</button>
</form>
""";
        }

        var rows = shipments.Count == 0
            ? "<tr><td colspan='11'>Bugün için kayıt bulunmuyor.</td></tr>"
            : string.Join("", shipments.Select((shipment, index) => $$"""
<tr class="{{RowClass(shipment.Status)}}">
  <td>{{(shipment.SequenceNumber == 0 ? index + 1 : shipment.SequenceNumber)}}</td>
  <td>{{Encode(shipment.CreatedAt)}}</td>
  <td>{{Encode(shipment.TruckPlate)}}</td>
  <td>{{Encode(shipment.TrailerPlate)}}</td>
  <td>{{Encode(shipment.DriverName)}}</td>
  <td>{{Encode(shipment.IdentityNumber)}}</td>
  <td>{{Encode(shipment.DriverPhone)}}</td>
  <td>{{Encode(shipment.DestinationAddress)}}</td>
  <td>{{Encode(shipment.VehicleEmptyWeight)}}</td>
  <td class="{{(string.IsNullOrWhiteSpace(shipment.Notes) ? "" : "note-cell")}}">{{Encode(shipment.Notes)}}</td>
  <td>
    <div class="row-actions">
      {{StatusButton(shipment.Id, shipment.Status, ShipmentStatuses.Called, "status-yellow", "Çağrıldı")}}
      {{StatusButton(shipment.Id, shipment.Status, ShipmentStatuses.Loading, "status-blue", "Yüklemede")}}
      {{StatusButton(shipment.Id, shipment.Status, ShipmentStatuses.Exited, "status-green", "Çıkış Yaptı")}}
      {{StatusButton(shipment.Id, shipment.Status, ShipmentStatuses.NotArrived, "status-red", "Gelmedi")}}
      <a class="action-link" href="/shipments/{{shipment.Id}}/edit">Düzenle</a>
      <form method="post" action="/shipments/{{shipment.Id}}/delete" onsubmit="return confirm('Bu kaydı silmek istiyor musunuz?')">
        <button class="danger" type="submit">Sil</button>
      </form>
    </div>
  </td>
</tr>
"""));

        var alert = string.IsNullOrWhiteSpace(message) ? "" : $"<div class='alert success'>{Encode(message)}</div>";

        return $$"""
<!DOCTYPE html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Tir Kayit Sistemi</title>
  <style>{{Css}}</style>
</head>
<body>
  <div class="topbar">
    <div>
      <strong>Tir Kayit Sistemi</strong>
      <div class="subtle">Bugün: {{today:dd.MM.yyyy}}</div>
    </div>
    <div class="top-actions">
      <a href="/history">Arşiv</a>
      <a href="/account">Hesabım</a>
      {{usersLink}}
      <form method="post" action="/logout">
        <button type="submit">Çıkış</button>
      </form>
    </div>
  </div>

  <main class="layout single">
    <section class="card">
      <div class="card-head">
        <div>
          <h2>{{today:dd.MM.yyyy}}</h2>
          <p class="subtle">{{Encode(fullName)}} ({{Encode(username)}}) olarak giriş yaptınız.</p>
        </div>
        <div class="card-tools">
          <div class="status-guide">
            <div><span class="guide-pill status-yellow">Sarı</span> Araç Çağrıldı - Araç kantar içerisine çağrıldı</div>
            <div><span class="guide-pill status-blue">Mavi</span> Araç Yükleniyor - Araç kantar yaptı. Yüklemesi yapılıyor</div>
            <div><span class="guide-pill status-green">Yeşil</span> Araç Çıkış Yaptı - Aracın yüklemesi yapıldı. İrsaliyesi kesildi ve çıkış yaptı</div>
            <div><span class="guide-pill status-red">Kırmızı</span> Araç Gelmedi - Araç fabrika sahasına henüz ulaşmadı.</div>
          </div>
          <button type="button" onclick="document.getElementById('shipment-modal').showModal()">Yeni Kayıt</button>
        </div>
      </div>
      {{alert}}
      <p class="subtle">Saat 00:00'dan sonra ekran otomatik olarak yeni günün boş listesine geçer. Eski kayıtlar silinmez, arşivde tutulur.</p>
      <div class="table-wrap">
        <table>
          <thead>
            <tr>
              <th>Sıra</th>
              <th>Saat</th>
              <th>Plaka</th>
              <th>Dorse</th>
              <th>Ad Soyad</th>
              <th>TC Kimlik No</th>
              <th>Telefon</th>
              <th>Gideceği Adres</th>
              <th>Araç Boşu</th>
              <th>Notlar</th>
              <th>İşlem</th>
            </tr>
          </thead>
          <tbody>{{rows}}</tbody>
        </table>
      </div>
      <div class="footer-actions">
        <a class="action-link report-link" href="/dashboard/report" download>Rapor Al</a>
      </div>
    </section>
  </main>

  <dialog id="shipment-modal" class="modal">
    <div class="modal-head">
      <div>
        <h3>Yeni Kayıt</h3>
        <p class="subtle">Gerekli alanları doldurup kaydı ekleyin.</p>
      </div>
      <button type="button" class="ghost" onclick="document.getElementById('shipment-modal').close()">Kapat</button>
    </div>
    <form method="post" action="/shipments" class="compact-grid">
      <label>Plaka *
        <input name="truckPlate" placeholder="34 ABC 123" required />
      </label>
      <label>Dorse *
        <input name="trailerPlate" placeholder="34 DEF 456" required />
      </label>
      <label>Ad Soyad *
        <input name="driverName" required />
      </label>
      <label>TC Kimlik No *
        <input name="identityNumber" inputmode="numeric" required />
      </label>
      <label>Cep Telefonu *
        <input name="driverPhone" placeholder="05xx xxx xx xx" required />
      </label>
      <label>Gideceği Adres *
        <input name="destinationAddress" required />
      </label>
      <label>Araç Boşu *
        <input name="vehicleEmptyWeight" required />
      </label>
      <label class="full">Notlar
        <textarea name="notes" rows="3"></textarea>
      </label>
      <div class="full modal-actions">
        <button type="button" class="ghost" onclick="document.getElementById('shipment-modal').close()">Vazgeç</button>
        <button type="submit">Kaydı Ekle</button>
      </div>
    </form>
  </dialog>
  <script>
    setInterval(function () {
      var modal = document.getElementById('shipment-modal');
      if (modal && modal.open) {
        return;
      }
      window.location.reload();
    }, 15000);
  </script>
</body>
</html>
""";
    }

    public static string History(DateOnly selectedDate, List<DateOnly> dates, List<ShipmentRecord> shipments, bool isAdmin, string message)
    {
        var options = string.Join("", dates.Select(date =>
            $"<option value='{date:yyyy-MM-dd}' {(date == selectedDate ? "selected" : "")}>{date:dd.MM.yyyy}</option>"));
        var messageBlock = string.IsNullOrWhiteSpace(message)
            ? ""
            : $"<div class='alert success'>{Encode(message)}</div>";
        var colSpan = isAdmin ? 11 : 10;
        static string ActionCell(ShipmentRecord shipment, bool isAdmin)
        {
            if (!isAdmin)
            {
                return "";
            }

            return $"<td><div class='row-actions'><a class='action-link' href='/shipments/{shipment.Id}/edit'>Düzenle</a><form method='post' action='/shipments/{shipment.Id}/delete' onsubmit=\"return confirm('Bu kaydı silmek istiyor musunuz?')\"><button class='danger' type='submit'>Sil</button></form></div></td>";
        }

        var rows = shipments.Count == 0
            ? $"<tr><td colspan='{colSpan}'>Bu gün için kayıt bulunmuyor.</td></tr>"
            : string.Join("", shipments.Select((shipment, index) => $$"""
<tr>
  <td>{{(shipment.SequenceNumber == 0 ? index + 1 : shipment.SequenceNumber)}}</td>
  <td>{{Encode(shipment.CreatedAt)}}</td>
  <td>{{Encode(shipment.TruckPlate)}}</td>
  <td>{{Encode(shipment.TrailerPlate)}}</td>
  <td>{{Encode(shipment.DriverName)}}</td>
  <td>{{Encode(shipment.IdentityNumber)}}</td>
  <td>{{Encode(shipment.DriverPhone)}}</td>
  <td>{{Encode(shipment.DestinationAddress)}}</td>
  <td>{{Encode(shipment.VehicleEmptyWeight)}}</td>
  <td class="{{(string.IsNullOrWhiteSpace(shipment.Notes) ? "" : "note-cell")}}">{{Encode(shipment.Notes)}}</td>
  {{ActionCell(shipment, isAdmin)}}
</tr>
"""));

        return $$"""
<!DOCTYPE html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Tir Kayit Sistemi</title>
  <style>{{Css}}</style>
</head>
<body>
  <div class="topbar">
    <div>
      <strong>Tir Kayit Sistemi</strong>
      <div class="subtle">Tarih bazlı inceleme</div>
    </div>
    <div class="top-actions">
      <a href="/dashboard">Panele Dön</a>
      <a href="/account">Hesabım</a>
    </div>
  </div>

  <main class="layout single">
    <section class="card">
      <div class="card-head">
        <h2>{{selectedDate:dd.MM.yyyy}} - {{shipments.Count}} araç</h2>
      </div>
      <form method="get" action="/history" class="history-filter">
        <label>Tarih Seç
          <select name="date">{{options}}</select>
        </label>
        <button type="submit">Göster</button>
      </form>
      {{messageBlock}}
      <div class="footer-actions">
        <a class="action-link report-link" href="/history/report?date={{selectedDate:yyyy-MM-dd}}" download>Rapor Al</a>
      </div>
      <div class="table-wrap">
        <table>
          <thead>
            <tr>
              <th>Sıra</th>
              <th>Saat</th>
              <th>Plaka</th>
              <th>Dorse</th>
              <th>Ad Soyad</th>
              <th>TC Kimlik No</th>
              <th>Telefon</th>
              <th>Gideceği Adres</th>
              <th>Araç Boşu</th>
              <th>Notlar</th>
              {{(isAdmin ? "<th>İşlem</th>" : "")}}
            </tr>
          </thead>
          <tbody>{{rows}}</tbody>
        </table>
      </div>
    </section>
  </main>
  <script>
    setInterval(function () {
      window.location.reload();
    }, 15000);
  </script>
</body>
</html>
""";
    }

    public static string EditShipment(ShipmentRecord shipment, string message)
    {
        var alert = string.IsNullOrWhiteSpace(message) ? "" : $"<div class='alert'>{Encode(message)}</div>";
        var returnUrl = shipment.WorkDate == Dates.Today().ToString("yyyy-MM-dd")
            ? "/dashboard"
            : $"/history?date={shipment.WorkDate}";

        return $$"""
<!DOCTYPE html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Tir Kayit Sistemi</title>
  <style>{{Css}}</style>
</head>
<body>
  <div class="topbar">
    <div>
      <strong>Tir Kayit Sistemi</strong>
      <div class="subtle">Kayıt düzenleme</div>
    </div>
    <div class="top-actions">
      <a href="{{returnUrl}}">Geri Dön</a>
      <a href="/account">Hesabım</a>
    </div>
  </div>
  <main class="layout single">
    <section class="card">
      <h2>Kaydı Düzenle</h2>
      {{alert}}
      <form method="post" action="/shipments/{{shipment.Id}}/edit" class="compact-grid">
        <label>Plaka *
          <input name="truckPlate" value="{{Encode(shipment.TruckPlate)}}" required />
        </label>
        <label>Dorse *
          <input name="trailerPlate" value="{{Encode(shipment.TrailerPlate)}}" required />
        </label>
        <label>Ad Soyad *
          <input name="driverName" value="{{Encode(shipment.DriverName)}}" required />
        </label>
        <label>TC Kimlik No *
          <input name="identityNumber" value="{{Encode(shipment.IdentityNumber)}}" required />
        </label>
        <label>Cep Telefonu *
          <input name="driverPhone" value="{{Encode(shipment.DriverPhone)}}" required />
        </label>
        <label>Gideceği Adres *
          <input name="destinationAddress" value="{{Encode(shipment.DestinationAddress)}}" required />
        </label>
        <label>Araç Boşu *
          <input name="vehicleEmptyWeight" value="{{Encode(shipment.VehicleEmptyWeight)}}" required />
        </label>
        <label class="full">Notlar
          <textarea name="notes" rows="3">{{Encode(shipment.Notes)}}</textarea>
        </label>
        <div class="full modal-actions">
          <a class="action-link neutral-link" href="{{returnUrl}}">Vazgeç</a>
          <button type="submit">Kaydı Güncelle</button>
        </div>
      </form>
    </section>
  </main>
</body>
</html>
""";
    }

    public static string Users(List<AppUser> users, string message)
    {
        var queryMessage = string.IsNullOrWhiteSpace(message)
            ? ""
            : $"<div class='alert success'>{Encode(message)}</div>";
        var rows = string.Join("", users.Select(user => $$"""
<tr>
  <td>{{Encode(user.FullName)}}</td>
  <td>{{Encode(user.Username)}}</td>
  <td>
    <form method="post" action="/users/{{Encode(user.Username)}}/reset-password" class="inline-form">
      <input type="password" name="password" placeholder="Yeni parola" required />
      <button type="submit">Parolayı Sıfırla</button>
    </form>
  </td>
  <td>
    {{(user.Username.Equals("admin", StringComparison.OrdinalIgnoreCase)
        ? "<span class='subtle'>Silinemez</span>"
        : $"<form method='post' action='/users/{Encode(user.Username)}/delete' onsubmit=\"return confirm('Bu kullanıcıyı silmek istiyor musunuz?')\"><button class='danger' type='submit'>Sil</button></form>")}}
  </td>
</tr>
"""));

        return $$"""
<!DOCTYPE html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Tir Kayit Sistemi</title>
  <style>{{Css}}</style>
</head>
<body>
  <div class="topbar">
    <div>
      <strong>Tir Kayit Sistemi</strong>
      <div class="subtle">Maksimum 5-6 kullanıcı için hızlı yönetim ekranı.</div>
    </div>
    <div class="top-actions">
      <a href="/dashboard">Panele Dön</a>
      <a href="/account">Hesabım</a>
    </div>
  </div>
  <main class="layout single">
    <section class="card">
      <div class="card-head">
        <h2>Yeni Kullanıcı Ekle</h2>
      </div>
      <form method="post" action="/users" class="compact-grid user-grid">
        <label>Ad Soyad
          <input name="fullName" required />
        </label>
        <label>Kullanıcı Adı
          <input name="username" required />
        </label>
        <label>Şifre
          <input type="password" name="password" required />
        </label>
        <div class="full">
          <button type="submit">Kullanıcıyı Ekle</button>
        </div>
      </form>
    </section>
    <section class="card">
      {{queryMessage}}
      <table>
        <thead>
          <tr>
            <th>Ad Soyad</th>
            <th>Kullanıcı Adı</th>
            <th>Parola Sıfırla</th>
            <th>Sil</th>
          </tr>
        </thead>
        <tbody>{{rows}}</tbody>
      </table>
    </section>
  </main>
</body>
</html>
""";
    }

    public static string Account(AppUser user, string message)
    {
        var alert = string.IsNullOrWhiteSpace(message)
            ? ""
            : $"<div class='alert success'>{Encode(message)}</div>";

        return $$"""
<!DOCTYPE html>
<html lang="tr">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Tir Kayit Sistemi</title>
  <style>{{Css}}</style>
</head>
<body>
  <div class="topbar">
    <div>
      <strong>Tir Kayit Sistemi</strong>
      <div class="subtle">Hesap ayarları</div>
    </div>
    <div class="top-actions">
      <a href="/dashboard">Panele Dön</a>
    </div>
  </div>
  <main class="layout single">
    <section class="card">
      <h2>Hesabım</h2>
      <p class="subtle">Kullanıcı adı: <strong>{{Encode(user.Username)}}</strong></p>
      {{alert}}
      <form method="post" action="/account/password" class="stack narrow-form">
        <label>Yeni Şifre
          <input type="password" name="password" required />
        </label>
        <button type="submit">Parolayı Değiştir</button>
      </form>
    </section>
  </main>
</body>
</html>
""";
    }

    private static string Encode(string value) => System.Net.WebUtility.HtmlEncode(value);

    private const string Css = """
body {
  margin: 0;
  font-family: "Segoe UI", sans-serif;
  background: #f3f6fb;
  color: #1f2937;
}

.login-body {
  min-height: 100vh;
  display: grid;
  place-items: center;
  background: linear-gradient(135deg, #dbeafe, #eff6ff 45%, #f8fafc);
}

.login-card,
.card {
  background: white;
  border-radius: 18px;
  box-shadow: 0 18px 50px rgba(15, 23, 42, 0.08);
}

.login-card {
  width: min(420px, calc(100vw - 32px));
  padding: 32px;
}

.topbar {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 16px;
  padding: 20px 28px;
  background: #0f172a;
  color: white;
}

.top-actions {
  display: flex;
  align-items: center;
  gap: 12px;
}

.row-actions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 8px;
}

.footer-actions {
  display: flex;
  justify-content: flex-end;
  margin-top: 16px;
}

.inline-form {
  display: flex;
  align-items: center;
  gap: 8px;
}

.inline-form input {
  min-width: 140px;
}

.layout {
  display: grid;
  grid-template-columns: 420px 1fr;
  gap: 20px;
  padding: 24px;
}

.layout.single {
  grid-template-columns: 1fr;
}

.card {
  padding: 24px;
}

.narrow-form {
  max-width: 420px;
}

.card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  margin-bottom: 16px;
}

.card-tools {
  display: flex;
  align-items: center;
  justify-content: center;
  flex: 1;
  gap: 16px;
}

.status-guide {
  display: grid;
  gap: 6px;
  text-align: center;
  font-size: 13px;
  width: 100%;
  max-width: 760px;
  margin: 0 auto;
}

.guide-pill,
.status-btn {
  border-radius: 10px;
  font-weight: 700;
}

.guide-pill {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 72px;
  padding: 4px 8px;
  color: white;
}

.stack,
.grid,
.history-filter,
.compact-grid {
  display: grid;
  gap: 14px;
}

.grid {
  grid-template-columns: 1fr 1fr;
}

.compact-grid {
  grid-template-columns: repeat(2, minmax(0, 1fr));
}

.user-grid {
  grid-template-columns: repeat(3, minmax(0, 1fr));
}

.full {
  grid-column: 1 / -1;
}

label {
  display: grid;
  gap: 6px;
  font-size: 14px;
  font-weight: 600;
}

input,
textarea,
select,
button {
  font: inherit;
}

input,
textarea,
select {
  border: 1px solid #cbd5e1;
  border-radius: 10px;
  padding: 10px 12px;
  background: #fff;
}

button,
a {
  transition: 0.2s ease;
}

button {
  border: 0;
  border-radius: 10px;
  padding: 10px 16px;
  background: #2563eb;
  color: white;
  cursor: pointer;
  font-weight: 700;
}

button:hover,
a:hover {
  opacity: 0.9;
}

button.danger {
  background: #dc2626;
}

button.ghost {
  background: #e2e8f0;
  color: #0f172a;
}

button.status-btn {
  padding: 8px 12px;
  min-height: 40px;
}

.status-yellow {
  background: #eab308;
  color: #1f2937;
}

.status-blue {
  background: #2563eb;
  color: white;
}

.status-green {
  background: #16a34a;
  color: white;
}

.status-red {
  background: #dc2626;
  color: white;
}

.active-status {
  box-shadow: 0 0 0 3px rgba(15, 23, 42, 0.18) inset;
}

a {
  color: #dbeafe;
  text-decoration: none;
}

a.action-link {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-height: 40px;
  padding: 0 14px;
  border-radius: 10px;
  background: #e2e8f0;
  color: #0f172a;
  font-weight: 700;
}

a.neutral-link {
  background: #e2e8f0;
  color: #0f172a;
}

a.report-link {
  background: #0f766e;
  color: white;
}

.table-wrap {
  overflow-x: auto;
}

table {
  width: 100%;
  border-collapse: collapse;
  border: 1px solid #cbd5e1;
  background: white;
}

th,
td {
  padding: 12px 10px;
  border-bottom: 1px solid #e5e7eb;
  border-right: 1px solid #dbe4f0;
  text-align: left;
  font-size: 14px;
}

th:last-child,
td:last-child {
  border-right: 0;
}

th {
  background: #eff6ff;
}

tr.row-yellow td {
  background: #fde68a;
}

tr.row-blue td {
  background: #93c5fd;
}

tr.row-green td {
  background: #86efac;
}

tr.row-red td {
  background: #fca5a5;
}

.note-cell {
  color: #b91c1c;
  font-weight: 700;
}

.subtle,
.hint {
  color: #64748b;
}

.alert {
  padding: 12px 14px;
  border-radius: 10px;
  background: #fee2e2;
  color: #991b1b;
  margin-bottom: 12px;
}

.alert.success {
  background: #dcfce7;
  color: #166534;
}

.modal {
  width: min(760px, calc(100vw - 24px));
  border: 0;
  border-radius: 18px;
  padding: 24px;
  box-shadow: 0 24px 80px rgba(15, 23, 42, 0.28);
}

.modal::backdrop {
  background: rgba(15, 23, 42, 0.45);
}

.modal-head,
.modal-actions {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}

@media (max-width: 960px) {
  .layout {
    grid-template-columns: 1fr;
  }

  .grid {
    grid-template-columns: 1fr;
  }

  .compact-grid,
  .user-grid {
    grid-template-columns: 1fr;
  }

  .topbar {
    flex-direction: column;
    align-items: flex-start;
  }

  .card-head,
  .card-tools {
    flex-direction: column;
    align-items: flex-start;
  }
}
""";
}
