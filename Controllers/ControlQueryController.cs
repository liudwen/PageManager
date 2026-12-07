using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace PageManager.Controllers;

[Route("PageManager/control-query")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ControlQueryController(PageManagerSettings settings, BsFrameSqlCodec codec,
    ILogger<ControlQueryController> logger) : Controller
{
    private static readonly Regex StaticId = new(@"\A[A-Za-z0-9_.-]{1,128}\z");

    [HttpGet("")]
    public IActionResult Index(int? systemId, string? number, string? controlId) =>
        ValidContext(systemId, number, controlId) ? View() : BadRequest("页面或控件编号无效。");

    [HttpGet("data")]
    public async Task<IActionResult> Read(int? systemId, string? number, string? controlId, CancellationToken ct)
    {
        if (!ValidContext(systemId, number, controlId)) return BadRequest(new { message = "页面或控件编号无效。" });
        QueryBinding binding;
        QueryRow? row;
        int references;
        QueryPage? ownerPage = null;
        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            var found = await ReadBinding(connection, null, systemId!.Value, number!, controlId, ct);
            if (found is null) return NotFound(new { message = "找不到对应的页面或查询控件。" });
            binding = found;
            if (!HasStaticId(binding))
                return Json(new { binding, editable = false });
            row = await ReadRow(connection, null, binding, ct);
            using var count = CreateCommand(connection, null, $$"""
                SELECT COUNT(*) FROM dbo.sys_z_control WHERE ctype IN ({{(binding.IsTree ? "102" : "100,101")}})
                AND LTRIM(RTRIM(sql))=@funcid;
                """, binding.FuncId);
            references = (int)(await count.ExecuteScalarAsync(ct))!;
            if (binding.IsTable)
                ownerPage = await ReadOwnerPage(connection, binding.FuncId, ct);
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "读取控件查询失败。页面 {PageNumber}", number);
            return StatusCode(503, new { message = "页面配置库暂时未响应，请重新加载。" });
        }

        string definition;
        var hasScopeDefinition = false;
        try
        {
            var source = await ReadDefinition(row, ct);
            if (source is null) definition = ReportQueryDefinition.Template(binding.Kind);
            else if (binding.IsTree) (definition, hasScopeDefinition) = (source, true);
            else (definition, hasScopeDefinition) = ReportQueryDefinition.Project(source, binding.IsTable);
        }
        catch (Exception ex) when (IsCodecFailure(ex))
        {
            return CodecError(ex, binding.FuncId);
        }
        catch (InvalidDataException ex)
        {
            return UnprocessableEntity(new { message = ex.Message });
        }
        catch (XmlException)
        {
            return UnprocessableEntity(new { message = "数据库中的 XML 格式有误，无法识别页面与表格节点。" });
        }
        var config = row is null ? null : new
        {
            row.Title, row.SystemId, row.Locked, row.Stopped, row.SaveTime, row.Version
        };
        return Json(new { binding, editable = true, references, config, definition, hasScopeDefinition, ownerPage });
    }

    [HttpPost("data")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int? systemId, string? number, string? controlId,
        [FromBody] QueryChange? change, CancellationToken ct)
    {
        if (!ValidContext(systemId, number, controlId) || change is null || !ModelState.IsValid ||
            change.FuncId is null || !StaticId.IsMatch(change.FuncId) || change.Title is null ||
            change.Stopped is null || string.IsNullOrWhiteSpace(change.Title) || change.Title.Length > 256)
            return BadRequest(new { message = "请核对功能编号、标题和停用标记。" });

        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            var binding = await ReadBinding(connection, null, systemId!.Value, number!, controlId, ct);
            if (binding is null || !HasStaticId(binding) || binding.FuncId != change.FuncId || binding.Kind != change.Kind)
                return BindingConflict();
            var previous = await ReadRow(connection, null, binding, ct);
            if (previous?.Version != change.Version) return VersionConflict();
            if (previous?.Locked == true) return Locked();
            var canEditMetadata = !binding.IsTable || previous is null;
            var title = canEditMetadata ? change.Title.Trim() : previous!.Title;
            var stopped = canEditMetadata ? change.Stopped.Value : previous!.Stopped;
            if (canEditMetadata && !await ValidTitle(connection, title, ct))
                return BadRequest(new { message = "标题超过 256 字节，或包含数据库无法保存的字符。" });

            string? encrypted = null;
            if (change.Definition is not null)
            {
                try
                {
                    var source = binding.IsTree ? null : await ReadDefinition(previous, ct);
                    var merged = ReportQueryDefinition.Merge(binding.Kind, change.Definition, source);
                    encrypted = await codec.ConvertAsync("encrypt", merged, ct);
                }
                catch (Exception ex) when (IsCodecFailure(ex)) { return CodecError(ex, binding.FuncId); }
                catch (InvalidDataException ex) { return BadRequest(new { message = ex.Message }); }
                catch (XmlException ex)
                {
                    return BadRequest(new { message = $"查询 XML 格式有误（第 {ex.LineNumber} 行，第 {ex.LinePosition} 列）。" });
                }
            }
            else if (previous is null || previous.Sql.Length == 0)
            {
                return BadRequest(new { message = "请填写查询 XML。" });
            }

            using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
            var currentBinding = await ReadBinding(connection, transaction, systemId.Value, number!, controlId, ct);
            if (currentBinding?.FuncId != binding.FuncId || currentBinding.Kind != binding.Kind)
                return BindingConflict();
            var current = await ReadRow(connection, transaction, binding, ct);
            if (current?.Version != change.Version) return VersionConflict();
            if (current?.Locked == true) return Locked();
            var table = TableName(binding);
            var sql = current is null ? $"""
                INSERT dbo.{table} (funcid,sysid,title,sql,savetime,isstop,stopdate)
                VALUES (@funcid,@system,@title,@sql,GETDATE(),@stopped,CASE WHEN @stopped=1 THEN GETDATE() END);
                """ : $"""
                UPDATE dbo.{table} SET title=@title, sql=COALESCE(@sql,sql), savetime=GETDATE(),
                    stopdate=CASE WHEN @stopped=isstop THEN stopdate WHEN @stopped=1 THEN GETDATE() END,
                    stopuser=CASE WHEN @stopped=isstop THEN stopuser ELSE NULL END, isstop=@stopped
                WHERE funcid=@funcid;
                """;
            using var command = CreateCommand(connection, transaction, sql, binding.FuncId);
            command.Parameters.Add("@system", SqlDbType.Int).Value = systemId.Value;
            command.Parameters.Add("@title", SqlDbType.NVarChar, 256).Value = title;
            command.Parameters.Add("@stopped", SqlDbType.Bit).Value = stopped;
            command.Parameters.Add("@sql", SqlDbType.VarChar, -1).Value = (object?)encrypted ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(ct);
            transaction.Commit();
            return Json(new { saved = true });
        }
        catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627)
        {
            return VersionConflict();
        }
        catch (SqlException ex)
        {
            logger.LogError(ex, "保存控件查询失败。页面 {PageNumber}", number);
            return StatusCode(500, new { message = "保存未确认，请重新加载后检查查询配置。" });
        }
    }

    private IActionResult BindingConflict() => Conflict(new { message = "控件的查询绑定已变化，请重新打开管理界面。" });
    private IActionResult VersionConflict() => Conflict(new { message = "查询配置已被其他操作修改，请重新加载后再保存。" });
    private IActionResult Locked() => Conflict(new { message = "此查询已锁定，当前可以查看。" });

    private IActionResult CodecError(Exception error, string funcId)
    {
        logger.LogWarning(error, "BSFrame 查询编解码不可用。功能编号 {FuncId}", funcId);
        return StatusCode(503, new { message = "BSFrame 查询编解码不可用，请检查 BsFrameRuntimeDirectory 配置与运行库授权。" });
    }

    private static bool IsCodecFailure(Exception error) =>
        error is not InvalidDataException && error is (InvalidOperationException or System.ComponentModel.Win32Exception or IOException);

    private static bool ValidContext(int? systemId, string? number, string? controlId) =>
        systemId is not null && number is { Length: > 0 and <= 128 } && controlId is null or { Length: > 0 and <= 128 };

    private static bool HasStaticId(QueryBinding binding) =>
        StaticId.IsMatch(binding.FuncId) && (!binding.IsTable || binding.FuncId.Length <= 64);

    private static bool LooksLikeXml(string text) => text.TrimStart().TrimStart('\uFEFF').StartsWith('<');
    private static string TableName(QueryBinding binding) => binding.IsTree ? "sys_treesql" : "sys_reportsql";
    private async Task<string?> ReadDefinition(QueryRow? row, CancellationToken ct)
    {
        if (row?.Sql is not { Length: > 0 } stored) return null;
        return LooksLikeXml(stored) ? stored : await codec.ConvertAsync("decrypt", stored, ct);
    }

    private static async Task<bool> ValidTitle(SqlConnection conn, string title, CancellationToken ct)
    {
        using var command = CreateCommand(conn, null, """
            SELECT CASE WHEN DATALENGTH(v.encoded) <= 256 AND
                 CONVERT(varbinary(max),CONVERT(nvarchar(max),v.encoded))=CONVERT(varbinary(max),@title)
                 THEN 1 ELSE 0 END
            FROM (VALUES (CONVERT(varchar(max), @title COLLATE Chinese_PRC_CI_AS))) AS v(encoded);
            """);
        command.Parameters.Add("@title", SqlDbType.NVarChar, 256).Value = title;
        return (int)(await command.ExecuteScalarAsync(ct))! == 1;
    }

    private static async Task<QueryBinding?> ReadBinding(SqlConnection conn, SqlTransaction? tx,
        int systemId, string page, string? controlId, CancellationToken ct)
    {
        using var command = CreateCommand(conn, tx, controlId is null ? """
            SELECT '', '', CONVERT(decimal(18,0),0), mcid, title
            FROM dbo.sys_z_container WHERE sysid=@system AND mcid=@page;
            """ : """
            SELECT c.ctrl,c.label,c.ctype,c.sql,p.title
            FROM dbo.sys_z_control AS c JOIN dbo.sys_z_container AS p ON p.mcid=c.mcid
            WHERE p.sysid=@system AND p.mcid=@page AND c.cid=@control AND c.ctype IN (100,101,102);
            """);
        command.Parameters.Add("@system", SqlDbType.Int).Value = systemId;
        command.Parameters.Add("@page", SqlDbType.NVarChar, 128).Value = page;
        if (controlId is not null) command.Parameters.Add("@control", SqlDbType.NVarChar, 128).Value = controlId;
        using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetString(1),
            decimal.ToInt32(reader.GetDecimal(2)), reader.GetString(3).Trim(), reader.GetString(4)) : null;
    }

    private static async Task<QueryPage?> ReadOwnerPage(SqlConnection conn, string funcId, CancellationToken ct)
    {
        using var command = CreateCommand(conn, null, """
            SELECT sysid,mcid,title FROM dbo.sys_z_container WHERE mcid=@funcid;
            """, funcId);
        using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    private static async Task<QueryRow?> ReadRow(SqlConnection conn, SqlTransaction? tx, QueryBinding binding, CancellationToken ct)
    {
        var table = TableName(binding);
        var hint = tx is null ? "" : "WITH (UPDLOCK)";
        using var command = CreateCommand(conn, tx, $"""
            SELECT sysid,title,sql,islock,isstop,savetime
            FROM dbo.{table} {hint} WHERE funcid=@funcid;
            """, binding.FuncId);
        using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var row = new QueryRow(reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
            reader.GetBoolean(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetDateTime(5), "");
        return row with { Version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(row))) };
    }

    private static SqlCommand CreateCommand(SqlConnection conn, SqlTransaction? tx, string sql, string? funcId = null)
    {
        var command = conn.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        command.CommandTimeout = 10;
        if (funcId is not null) command.Parameters.Add("@funcid", SqlDbType.VarChar, 128).Value = funcId;
        return command;
    }

    private sealed record QueryBinding(string Name, string Label, int Type, string FuncId, string PageTitle)
    {
        public bool IsTree => Type == 102;
        public bool IsTable => Type is 100 or 101;
        public string Kind => IsTree ? "tree" : IsTable ? "report" : "page";
    }

    private sealed record QueryPage(int SystemId, string Number, string Title);
    private sealed record QueryRow(int SystemId, string Title, string Sql, bool Locked, bool Stopped,
        DateTime? SaveTime, string Version);
}

public sealed record QueryChange(string? Kind, string? FuncId, string? Version, string? Title, bool? Stopped,
    string? Definition);
