if (args is ["--bsframe-sql-codec", var mode, var runtimeDirectory])
{
    return await BsFrameSqlCodec.RunWorker(mode, runtimeDirectory);
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();

var port = builder.Configuration.GetValue("PageManager:Port", 8890);
builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(port));
builder.Services.AddControllersWithViews();
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "LocalPageManager.Antiforgery";
    options.Cookie.SameSite = SameSiteMode.Strict;
});

var connectionString = builder.Configuration.GetConnectionString("PageDatabase");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("请配置 ConnectionStrings:PageDatabase。");

var previewAddress = builder.Configuration["PageManager:PreviewBaseUrl"];
if (!Uri.TryCreate(previewAddress, UriKind.Absolute, out var previewBase) ||
    previewBase.Scheme is not ("http" or "https") ||
    previewBase.UserInfo.Length > 0 || previewBase.Query.Length > 0 || previewBase.Fragment.Length > 0)
    throw new InvalidOperationException("请将 PageManager:PreviewBaseUrl 配置为 BSFrame 的 HTTP 或 HTTPS 根地址。");

builder.Services.AddSingleton(new PageManagerSettings(connectionString, new Uri(previewBase.AbsoluteUri.TrimEnd('/') + "/")));
builder.Services.AddSingleton(new BsFrameSqlCodec(Path.GetFullPath(
    builder.Configuration["PageManager:BsFrameRuntimeDirectory"] ?? ".",
    builder.Environment.ContentRootPath)));

var app = builder.Build();
app.UseStaticFiles();
app.MapControllers();
app.Run();
return 0;

public sealed record PageManagerSettings(string ConnectionString, Uri PreviewBaseUri);
