using System.Data;
using System.ComponentModel.DataAnnotations;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace PageManager.Controllers;

[Route("PageManager")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PageManagerController : Controller
{
    private const string SystemsSql = @"
        SELECT sysid FROM dbo.sys_systemlist
        UNION
        SELECT sysid FROM dbo.sys_z_container";

    private const string PageSettingsVersion = @"
        CONVERT(varchar(64), HASHBYTES('SHA2_256', (
            SELECT c.title, c.entityid, c.keyfield, c.classname, c.template, c.connectname,
                   c.tableflag, c.hastree, c.hasdate, c.hasupload, c.checkpurview, c.lowbrowser
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        )), 2)";

    private static readonly Regex PageNumber = new(
        @"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant);

    private readonly ILogger<PageManagerController> _logger;
    private readonly PageManagerSettings _settings;

    public PageManagerController(ILogger<PageManagerController> logger, PageManagerSettings settings)
    {
        _logger = logger;
        _settings = settings;
    }

    [HttpGet("page-settings")]
    public async Task<IActionResult> ReadSettings(int? systemId, string? number, CancellationToken cancellationToken)
    {
        if (systemId is null || number is null || !PageNumber.IsMatch(number))
            return BadRequest(new { message = "系统或页面编号无效。" });

        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $@"
            SELECT c.title, c.entityid, c.keyfield, c.classname, c.template, c.connectname,
                   c.tableflag, c.hastree, c.hasdate, c.hasupload, c.checkpurview, c.lowbrowser,
                   {PageSettingsVersion} AS version
            FROM dbo.sys_z_container AS c WHERE c.sysid = @systemId AND c.mcid = @number";
        AddPageParameters(command, systemId.Value, number);
        await connection.OpenAsync(cancellationToken);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return NotFound(new { message = "页面已不存在，请刷新列表。" });

        return Json(new
        {
            title = reader.GetString(0),
            entityId = reader.GetString(1),
            keyField = reader.GetString(2),
            className = reader.GetString(3),
            template = reader.GetString(4),
            connectName = reader.GetString(5),
            tableFlag = reader.GetInt16(6),
            hasTree = reader.GetInt16(7),
            hasDate = reader.GetInt16(8),
            hasUpload = reader.GetInt16(9),
            checkPurview = reader.GetInt16(10),
            lowBrowser = reader.GetInt16(11),
            version = reader.GetString(12)
        });
    }

    [HttpPost("page-settings")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateSettings(int? systemId, string? number, [FromBody] EditPageInput? input,
        CancellationToken cancellationToken)
    {
        if (systemId is null || number is null || !PageNumber.IsMatch(number))
            return BadRequest(new { message = "系统或页面编号无效。" });
        if (input is null || !ModelState.IsValid)
            return BadRequest(new { message = "请核对必填项和字段长度。" });

        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $@"
            IF EXISTS (
                SELECT 1 FROM (VALUES
                    (@title, 256), (@entityId, 128), (@keyField, 128), (@className, 256),
                    (@template, 128), (@connectName, 64)
                ) AS fields(value, byteLimit)
                CROSS APPLY (VALUES (CONVERT(varchar(max), fields.value COLLATE Chinese_PRC_CI_AS))) AS encoded(value)
                WHERE DATALENGTH(encoded.value) > fields.byteLimit
                   OR CONVERT(varbinary(max), CONVERT(nvarchar(max), encoded.value)) <>
                      CONVERT(varbinary(max), fields.value)
            )
                SELECT -1;
            ELSE
            BEGIN
                UPDATE c SET title = @title, entityid = @entityId, keyfield = @keyField,
                    classname = @className, template = @template, connectname = @connectName,
                    tableflag = @tableFlag, hastree = @hasTree, hasdate = @hasDate, hasupload = @hasUpload,
                    checkpurview = @checkPurview, lowbrowser = @lowBrowser
                FROM dbo.sys_z_container AS c
                WHERE c.sysid = @systemId AND c.mcid = @number AND {PageSettingsVersion} = @version;
                SELECT @@ROWCOUNT;
            END";
        AddPageParameters(command, systemId.Value, number);
        var title = input.Title.Trim();
        command.Parameters.Add("@title", SqlDbType.NVarChar, 256).Value = title;
        command.Parameters.Add("@entityId", SqlDbType.NVarChar, 128).Value = input.EntityId;
        command.Parameters.Add("@keyField", SqlDbType.NVarChar, 128).Value = input.KeyField;
        command.Parameters.Add("@className", SqlDbType.NVarChar, 256).Value = input.ClassName;
        command.Parameters.Add("@template", SqlDbType.NVarChar, 128).Value = input.Template;
        command.Parameters.Add("@connectName", SqlDbType.NVarChar, 64).Value = input.ConnectName;
        command.Parameters.Add("@tableFlag", SqlDbType.SmallInt).Value = input.TableFlag!.Value;
        command.Parameters.Add("@hasTree", SqlDbType.SmallInt).Value = input.HasTree!.Value;
        command.Parameters.Add("@hasDate", SqlDbType.SmallInt).Value = input.HasDate!.Value;
        command.Parameters.Add("@hasUpload", SqlDbType.SmallInt).Value = input.HasUpload!.Value;
        command.Parameters.Add("@checkPurview", SqlDbType.SmallInt).Value = input.CheckPurview!.Value;
        command.Parameters.Add("@lowBrowser", SqlDbType.SmallInt).Value = input.LowBrowser!.Value;
        command.Parameters.Add("@version", SqlDbType.VarChar, 64).Value = input.Version;

        try
        {
            await connection.OpenAsync(cancellationToken);
            var result = (int)(await command.ExecuteScalarAsync(cancellationToken))!;
            return result switch
            {
                -1 => BadRequest(new { message = "有字段超出数据库字节限制，或包含无法保存的字符。" }),
                0 => Conflict(new { message = "页面已被修改或删除。请重新打开编辑窗口获取最新配置。" }),
                _ => Json(new { number, title })
            };
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "更新页面失败。系统编号 {SystemId}，页面编号 {PageNumber}", systemId, number);
            return StatusCode(500, new { message = "保存失败，请重新打开页面确认最新配置。" });
        }
    }

    [HttpGet("")]
    [HttpGet("/")]
    public IActionResult Index() => View();

    [HttpGet("systems")]
    public async Task<IActionResult> Systems(CancellationToken cancellationToken)
    {
        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $@"
            SELECT ids.sysid,
                   CASE WHEN ids.sysid = -1 THEN N'共享页面'
                        ELSE COALESCE(NULLIF(s.sysname, ''), N'未命名系统') END AS title
            FROM ({SystemsSql}) AS ids
            LEFT JOIN dbo.sys_systemlist AS s ON s.sysid = ids.sysid
            ORDER BY ids.sysid";
        await connection.OpenAsync(cancellationToken);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var systems = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
            systems.Add(new { id = reader.GetInt32(0), title = reader.GetString(1) });

        return Json(systems);
    }

    [HttpGet("pages")]
    public async Task<IActionResult> Pages(int? systemId, CancellationToken cancellationToken)
    {
        if (systemId is null) return BadRequest(new { message = "请选择系统。" });

        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT mcid, title FROM dbo.sys_z_container
            WHERE sysid = @systemId ORDER BY mcid";
        command.Parameters.Add("@systemId", SqlDbType.Int).Value = systemId.Value;
        await connection.OpenAsync(cancellationToken);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var pages = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
            pages.Add(new { number = reader.GetString(0), title = reader.GetString(1) });

        return Json(pages);
    }

    [HttpPost("pages")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(int? systemId, string? number, string? title,
        CancellationToken cancellationToken)
    {
        number = number?.Trim();
        title = title?.Trim();
        if (systemId is null) return BadRequest(new { message = "请选择系统。" });
        if (number is null || !PageNumber.IsMatch(number))
            return BadRequest(new { message = "页面编号须为 1–128 位字母、数字、下划线或连字符。" });
        if (string.IsNullOrEmpty(title) || title.Length > 256)
            return BadRequest(new { message = "请输入页面标题（最多 256 个字符）。" });

        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $@"
            IF NOT EXISTS (SELECT 1 FROM ({SystemsSql}) AS ids WHERE sysid = @systemId)
                SELECT 0;
            ELSE IF DATALENGTH(CONVERT(varchar(max), @title COLLATE Chinese_PRC_CI_AS)) > 256
                 OR CONVERT(varbinary(max), CONVERT(nvarchar(max),
                        CONVERT(varchar(max), @title COLLATE Chinese_PRC_CI_AS))) <>
                    CONVERT(varbinary(max), @title)
                SELECT -1;
            ELSE
            BEGIN
                INSERT INTO dbo.sys_z_container (mcid, sysid, title)
                VALUES (@number, @systemId, @title COLLATE Chinese_PRC_CI_AS);
                SELECT 1;
            END";
        AddPageParameters(command, systemId.Value, number);
        command.Parameters.Add("@title", SqlDbType.NVarChar, 256).Value = title;

        try
        {
            await connection.OpenAsync(cancellationToken);
            var result = (int)(await command.ExecuteScalarAsync(cancellationToken))!;
            return result switch
            {
                0 => BadRequest(new { message = "所选系统已不存在，请刷新后重试。" }),
                -1 => BadRequest(new { message = "标题包含数据库无法保存的字符，或超过 256 字节。" }),
                _ => StatusCode(201, new { number, title })
            };
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return Conflict(new { message = "该页面编号已存在，页面编号在所有系统中唯一。" });
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "创建页面失败。系统编号 {SystemId}，页面编号 {PageNumber}", systemId, number);
            return StatusCode(500, new { message = "保存失败，请刷新列表确认页面是否已创建。" });
        }
    }

    [HttpGet("preview")]
    public async Task<IActionResult> Preview(int? systemId, string? number, CancellationToken cancellationToken)
    {
        if (systemId is null || number is null || !PageNumber.IsMatch(number))
            return BadRequest("页面编号无效或不支持运行预览。");

        using var connection = CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
            SELECT c.title, m.linkurl,
                   CASE WHEN c.template <> '' OR c.classname <> '' OR c.entityid NOT IN ('', '0')
                             OR EXISTS (SELECT 1 FROM dbo.sys_z_control WHERE mcid = c.mcid)
                             OR EXISTS (SELECT 1 FROM dbo.sys_z_layout WHERE mcid = c.mcid)
                             OR EXISTS (SELECT 1 FROM dbo.sys_z_containerext WHERE mcid = c.mcid)
                             OR EXISTS (SELECT 1 FROM dbo.sys_z_containerpty WHERE mcid = c.mcid)
                        THEN 1 ELSE 0 END AS hasContent
            FROM dbo.sys_z_container AS c
            OUTER APPLY (
                SELECT TOP (1) linkurl FROM dbo.sys_module
                WHERE sysid = @systemId AND isstop = 0
                  AND (linkurl LIKE 'ContentModelPage?%' OR linkurl LIKE 'ContentModelForm?%')
                  AND (CHARINDEX('?mcid=' + @number + '&', linkurl + '&') > 0
                    OR CHARINDEX('&mcid=' + @number + '&', linkurl + '&') > 0)
                ORDER BY CASE WHEN modulecode = @number THEN 0 ELSE 1 END, modulecode
            ) AS m
            WHERE c.sysid = @systemId AND c.mcid = @number";
        AddPageParameters(command, systemId.Value, number);
        await connection.OpenAsync(cancellationToken);
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return NotFound("页面已不存在。");

        var menuUrl = reader.IsDBNull(1) ? null : reader.GetString(1);
        if (menuUrl is null && reader.GetInt32(2) == 0)
        {
            var title = HtmlEncoder.Default.Encode(reader.GetString(0));
            return Content($@"<!doctype html><html lang=""zh-CN""><meta charset=""utf-8"">
                <title>{title}</title><body style=""font:16px system-ui;margin:32px;color:#24434a"">
                <h1 style=""font-size:22px"">{title}</h1><p>空白页面，尚未配置布局或控件。</p></body></html>",
                "text/html; charset=utf-8");
        }

        if (menuUrl is not null)
        {
            var separator = menuUrl.IndexOf('?');
            var route = menuUrl[..separator];
            var query = QueryHelpers.ParseQuery(menuUrl[separator..]);
            if ((route.Equals("ContentModelPage", StringComparison.OrdinalIgnoreCase) ||
                 route.Equals("ContentModelForm", StringComparison.OrdinalIgnoreCase)) &&
                query.TryGetValue("mcid", out var page) && page.Count == 1 &&
                string.Equals(page[0], number, StringComparison.OrdinalIgnoreCase) &&
                query.TryGetValue("fcid", out var function) && function.Count == 1 &&
                PageNumber.IsMatch(function.ToString()))
                return Redirect(new Uri(_settings.PreviewBaseUri, route + menuUrl[separator..]).AbsoluteUri);
        }

        return Redirect(new Uri(_settings.PreviewBaseUri, $"ContentModelPage?mcid={number}&fcid={number}").AbsoluteUri);
    }

    private SqlConnection CreateConnection() => new(_settings.ConnectionString);

    private static void AddPageParameters(SqlCommand command, int systemId, string number)
    {
        command.Parameters.Add("@systemId", SqlDbType.Int).Value = systemId;
        command.Parameters.Add("@number", SqlDbType.VarChar, 128).Value = number;
    }
}

public sealed class EditPageInput
{
    [Required, StringLength(256)]
    public string Title { get; init; } = "";

    [Required(AllowEmptyStrings = true), StringLength(128)]
    public required string EntityId { get; init; }

    [Required(AllowEmptyStrings = true), StringLength(128)]
    public required string KeyField { get; init; }

    [Required(AllowEmptyStrings = true), StringLength(256)]
    public required string ClassName { get; init; }

    [Required(AllowEmptyStrings = true), StringLength(128)]
    public required string Template { get; init; }

    [Required(AllowEmptyStrings = true), StringLength(64)]
    public required string ConnectName { get; init; }

    [Required]
    public short? TableFlag { get; init; }

    [Required]
    public short? HasTree { get; init; }

    [Required]
    public short? HasDate { get; init; }

    [Required]
    public short? HasUpload { get; init; }

    [Required]
    public short? CheckPurview { get; init; }

    [Required]
    public short? LowBrowser { get; init; }

    [Required, RegularExpression("[A-F0-9]{64}")]
    public string Version { get; init; } = "";
}
