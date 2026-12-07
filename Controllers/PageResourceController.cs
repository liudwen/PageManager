using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace PageManager.Controllers;

[Route("PageManager/resources")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PageResourceController(PageManagerSettings settings, ILogger<PageResourceController> logger) : Controller
{
    private static readonly Regex IdPattern = new(@"\A[A-Za-z0-9_.-]{1,128}\z");
    private static readonly Encoding ConfigurationEncoding = GetConfigurationEncoding();
    private const string ReadResources = """
        SELECT extid,sysid,exttype,extpath,minextpath,content,inhead,isstop
        FROM dbo.sys_z_containerext WHERE mcid=@page ORDER BY extid;
        """;

    [HttpGet("")]
    public IActionResult Index(int? systemId, string? number) =>
        ValidPage(systemId, number) ? View() : BadRequest("系统或页面编号无效。");

    [HttpGet("data")]
    public async Task<IActionResult> Read(int? systemId, string? number, CancellationToken ct)
    {
        if (!ValidPage(systemId, number)) return BadRequest(new { message = "系统或页面编号无效。" });
        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            using var command = CreateCommand(connection, null, systemId!.Value, number!, """
                SELECT title FROM dbo.sys_z_container WHERE sysid=@system AND mcid=@page;
                """ + ReadResources);
            using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return NotFound(new { message = "页面已不存在。" });
            var title = reader.GetString(0);
            await reader.NextResultAsync(ct);
            var resources = new List<ResourceRow>();
            while (await reader.ReadAsync(ct)) resources.Add(ReadRow(reader));
            return Json(new { title, resources });
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "读取页面资源失败。页面 {PageNumber}", number);
            return StatusCode(503, new { message = "页面配置库暂时未响应，请重新加载。" });
        }
    }

    [HttpPost("data")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int? systemId, string? number, [FromBody] ResourceChange? change, CancellationToken ct)
    {
        if (!ValidPage(systemId, number) || change is null || !ModelState.IsValid ||
            change.Action is not ("save" or "delete") || change.OriginalId is { Length: 0 or > 128 } ||
            (change.Action == "delete" && change.OriginalId is null))
            return BadRequest(new { message = "页面、资源编号或操作无效。" });

        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
            using var page = CreateCommand(connection, transaction, systemId!.Value, number!, """
                SELECT 1 FROM dbo.sys_z_container WITH (UPDLOCK) WHERE sysid=@system AND mcid=@page;
                """);
            if (await page.ExecuteScalarAsync(ct) is null)
                return NotFound(new { message = "页面已不存在。" });

            ResourceRow? original = null;
            if (change.OriginalId is not null)
            {
                using var find = CreateCommand(connection, transaction, systemId.Value, number!, """
                    SELECT extid,sysid,exttype,extpath,minextpath,content,inhead,isstop
                    FROM dbo.sys_z_containerext WHERE mcid=@page AND extid=@original;
                    """);
                find.Parameters.Add("@original", SqlDbType.NVarChar, 128).Value = change.OriginalId;
                using var reader = await find.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct))
                    return Conflict(new { message = "此资源已被删除或改名，请重新加载。" });
                original = ReadRow(reader);
                if (change.Version != original.Version)
                    return Conflict(new { message = "此资源已被其他操作修改，请重新加载后再试。" });
            }

            using var action = CreateCommand(connection, transaction, systemId.Value, number!, "");
            if (original is not null)
                action.Parameters.Add("@original", SqlDbType.NVarChar, 128).Value = original.Id;
            if (change.Action == "delete")
            {
                action.CommandText = "DELETE FROM dbo.sys_z_containerext WHERE mcid=@page AND extid=@original;";
            }
            else
            {
                var error = CheckValues(change, original);
                if (error is not null) return BadRequest(new { message = error });
                action.CommandText = original is null
                    ? """
                      INSERT dbo.sys_z_containerext (extid,mcid,sysid,exttype,extpath,minextpath,content,inhead,isstop)
                      VALUES (@id,@page,@system,@type,@path,@minPath,@content,@placement,@stopped);
                      """
                    : """
                      UPDATE dbo.sys_z_containerext SET extid=@id,exttype=@type,extpath=@path,minextpath=@minPath,
                          content=@content,inhead=@placement,isstop=@stopped
                      WHERE mcid=@page AND extid=@original;
                      """;
                action.Parameters.Add("@id", SqlDbType.NVarChar, 128).Value = change.Id!;
                action.Parameters.Add("@type", SqlDbType.Decimal).Value = change.Type!.Value;
                action.Parameters.Add("@path", SqlDbType.NVarChar, 256).Value = change.Path!;
                action.Parameters.Add("@minPath", SqlDbType.NVarChar, 256).Value = change.MinPath!;
                action.Parameters.Add("@content", SqlDbType.NVarChar, -1).Value = change.Content!;
                action.Parameters.Add("@placement", SqlDbType.Int).Value = change.Placement!.Value;
                action.Parameters.Add("@stopped", SqlDbType.Bit).Value = change.Stopped!.Value;
            }
            await action.ExecuteNonQueryAsync(ct);
            transaction.Commit();
            return Json(new { id = change.Id ?? original?.Id });
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627 or 1205)
        {
            return Conflict(new { message = "资源编号已被使用，或配置发生并发冲突。" });
        }
        catch (SqlException ex)
        {
            logger.LogError(ex, "保存页面资源失败。页面 {PageNumber}", number);
            return StatusCode(500, new { message = "保存未确认，请重新加载后检查资源。" });
        }
    }

    private static string? CheckValues(ResourceChange change, ResourceRow? original)
    {
        if (change.Id is null || (change.Id != original?.Id && !IdPattern.IsMatch(change.Id)))
            return "资源编号须为 1–128 位字母、数字、点、下划线或连字符。";
        if (change.Type is not (1 or 2 or 3 or 4) || change.Placement is not (0 or 1) || change.Stopped is null)
            return "请选择资源类型和加载位置。";
        if (!CanSaveText(change.Path, 256) || !CanSaveText(change.MinPath, 256))
            return "资源路径最多 256 字节，且必须可以用数据库编码保存。";
        if ((change.Path != original?.Path && InvalidPathCharacters(change.Path!)) ||
            (change.MinPath != original?.MinPath && InvalidPathCharacters(change.MinPath!)))
            return "文件路径不能包含引号、尖括号或换行。";
        if (!CanSaveText(change.Content, -1))
            return "内联内容包含数据库无法保存的字符。";
        if (change.Type is 1 or 2 && string.IsNullOrWhiteSpace(change.Path))
            return "外链资源需要填写文件路径。";
        if (change.Type is 3 or 4 && string.IsNullOrWhiteSpace(change.Content))
            return "内联资源需要填写代码内容。";
        return null;
    }

    private static bool InvalidPathCharacters(string path) => path.IndexOfAny(['"', '<', '>', '\r', '\n']) >= 0;

    private static bool CanSaveText(string? value, int maxBytes)
    {
        if (value is null || value.Contains('\0')) return false;
        try
        {
            var bytes = ConfigurationEncoding.GetBytes(value);
            return (maxBytes < 0 || bytes.Length <= maxBytes) && ConfigurationEncoding.GetString(bytes) == value;
        }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool ValidPage(int? systemId, string? number) =>
        systemId is not null && number is not null && IdPattern.IsMatch(number);

    private static ResourceRow ReadRow(SqlDataReader reader)
    {
        var value = new ResourceRow(reader.GetString(0), reader.GetInt32(1), reader.GetDecimal(2), reader.GetString(3),
            reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetBoolean(7), "");
        return value with { Version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value))) };
    }

    private static SqlCommand CreateCommand(SqlConnection connection, SqlTransaction? transaction,
        int systemId, string number, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 10;
        command.Transaction = transaction;
        command.Parameters.Add("@page", SqlDbType.VarChar, 128).Value = number;
        command.Parameters.Add("@system", SqlDbType.Int).Value = systemId;
        return command;
    }

    private static Encoding GetConfigurationEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private sealed record ResourceRow(string Id, int SystemId, decimal Type, string Path, string MinPath, string Content,
        int Placement, bool Stopped, string Version);
}

public sealed record ResourceChange(string? Action, string? OriginalId, string? Version, string? Id, int? Type,
    string? Path, string? MinPath, string? Content, int? Placement, bool? Stopped);
