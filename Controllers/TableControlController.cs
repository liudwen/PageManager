using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace PageManager.Controllers;

[Route("PageManager/table-control")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class TableControlController(PageManagerSettings settings, ILogger<TableControlController> logger) : Controller
{
    private static readonly Regex FunctionId = new(@"\A[A-Za-z0-9_.-]{1,64}\z");
    private static readonly Encoding ChineseEncoding = GetEncoding();
    private static readonly Schema Table = new("sys_z_table", false,
    [
        new("title", Size: 128), new("pagesize", SqlDbType.Int, "20"),
        new("selectmode", SqlDbType.SmallInt, "1"), new("shownumber", SqlDbType.SmallInt, "0"),
        new("autoselect", SqlDbType.SmallInt, "1"), new("selectall", SqlDbType.SmallInt, "0"),
        new("showselectall", SqlDbType.SmallInt, "0"), new("showexport", SqlDbType.SmallInt, "0"),
        new("onclick", Size: 128), new("ondblclick", Size: 128), new("onrightclick", Size: 128)
    ]);
    private static readonly Field[] ColumnFields =
    [
        new("orderno", SqlDbType.Int, "10"), new("field", Size: 64), new("title", Size: 64),
        new("width", SqlDbType.Decimal, "120"), new("align", Default: "center", Size: 10),
        new("hide", SqlDbType.Int, "0"), new("sort", SqlDbType.Int, "0"), new("fixed", Size: 8),
        new("sfield", Size: 128), new("precison", SqlDbType.Int, "-1"),
        new("rowno", SqlDbType.SmallInt, "1"), new("rowspan", SqlDbType.SmallInt, "1"),
        new("colspan", SqlDbType.SmallInt, "1"), new("totalRow", SqlDbType.Int, "0"),
        new("rowmerge", SqlDbType.Bit, "0"), new("totaltext", Size: 32), new("templet", Size: 256),
        new("titlestyle", Size: 1024), new("titledes", Size: 512)
    ];
    private static readonly Schema Columns = new("sys_z_tablecol", true, ColumnFields);
    private static readonly Schema Overrides = new("sys_z_tablecolset", true, ColumnFields);
    private static readonly Schema Filters = new("sys_z_tablefilter", true,
    [
        new("orderno", SqlDbType.Int, "10"), new("sfield", Size: 128), new("title", Size: 128),
        new("ctype", SqlDbType.Decimal, "1"), new("isstop", SqlDbType.Bit, "0"),
        new("funcname", Size: 64), new("property", Size: 1024), new("sql", Size: -1)
    ]);

    [HttpGet("")]
    public IActionResult Index(int? systemId, string? number, string? controlId) =>
        ValidContext(systemId, number, controlId) ? View() : BadRequest("页面或控件编号无效。");

    [HttpGet("data")]
    public async Task<IActionResult> Read(int? systemId, string? number, string? controlId, CancellationToken ct)
    {
        if (!ValidContext(systemId, number, controlId)) return BadRequest(new { message = "页面或控件编号无效。" });
        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            var binding = await ReadBinding(connection, transaction, systemId!.Value, number!, controlId!, ct);
            if (binding is null) return NotFound(new { message = "此页面上找不到该表格控件。" });
            if (!FunctionId.IsMatch(binding.FuncId))
                return Json(new { binding, editable = false });

            var table = (await ReadRows(connection, transaction, Table, binding.FuncId, ct)).SingleOrDefault();
            var columns = await ReadRows(connection, transaction, Columns, binding.FuncId, ct);
            var overrides = await ReadRows(connection, transaction, Overrides, binding.FuncId, ct);
            var filters = await ReadRows(connection, transaction, Filters, binding.FuncId, ct);
            using var query = Command(connection, transaction, """
                SELECT (SELECT COUNT(*) FROM dbo.sys_z_control WHERE ctype IN (100,101) AND sql=@funcid),
                       (SELECT COUNT(*) FROM dbo.sys_reportsql WHERE funcid=@funcid AND isstop=0);
                """, binding.FuncId);
            using var reader = await query.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var uses = reader.GetInt32(0);
            var hasQuery = reader.GetInt32(1) > 0;
            await reader.DisposeAsync();
            transaction.Commit();
            return Json(new
            {
                binding, editable = true, table, columns, overrides, filters, uses, hasQuery,
                defaults = new { table = Defaults(Table), columns = Defaults(Columns), filters = Defaults(Filters) }
            });
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "读取表格控件配置失败。页面 {PageNumber}", number);
            return StatusCode(503, new { message = "页面配置库暂时未响应，请重试。" });
        }
    }

    [HttpPost("data")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int? systemId, string? number, string? controlId,
        [FromBody] TableChange? change, CancellationToken ct)
    {
        var schema = change?.Section switch
        {
            "table" => Table, "columns" => Columns, "overrides" => Overrides, "filters" => Filters, _ => null
        };
        if (!ValidContext(systemId, number, controlId) || change is null || schema is null || !ModelState.IsValid ||
            change.Action is not ("save" or "delete") || (!schema.Ordered && (change.Action == "delete" || change.Order is not null)))
            return BadRequest(new { message = "表格配置项或操作无效。" });

        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(ct);
            using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
            var binding = await ReadBinding(connection, transaction, systemId!.Value, number!, controlId!, ct);
            if (binding is null || !FunctionId.IsMatch(binding.FuncId) || binding.FuncId != change.FuncId)
                return Conflict(new { message = "表格绑定已变化，请重新打开管理界面。" });

            var table = (await ReadRows(connection, transaction, Table, binding.FuncId, ct, forWrite: true)).SingleOrDefault();
            if (schema != Table && table is null)
                return Conflict(new { message = "请先建立表格主配置。" });
            var rows = schema == Table ? (table is null ? new List<ConfigRow>() : [table])
                : await ReadRows(connection, transaction, schema, binding.FuncId, ct);
            var current = schema == Table ? table : rows.Find(row => row.Order == change.Order);
            if (change.Order is not null && current is null ||
                (change.Order is not null || change.Version is not null || schema == Table) &&
                !string.Equals(current?.Version, change.Version, StringComparison.Ordinal))
                return Conflict(new { message = "此项配置已被其他操作修改，请重新加载后再保存。" });

            var system = current?.SystemId ?? table?.SystemId ?? systemId.Value;
            var action = change.Action;
            var key = schema.Ordered ? "AND orderno=@oldorder" : "";
            using var command = Command(connection, transaction, "", binding.FuncId);
            if (current?.Order is int oldOrder)
                command.Parameters.Add("@oldorder", SqlDbType.Int).Value = oldOrder;

            if (action == "delete")
            {
                if (current is null) return NotFound(new { message = "配置项不存在。" });
                if (schema == Columns && rows.Count == 1)
                    return Conflict(new { message = "表格至少需要一条默认列配置。" });
                command.CommandText = $"DELETE FROM dbo.{schema.Name} WHERE funcid=@funcid {key}";
            }
            else
            {
                if (!AddValues(command, schema, change.Values, out var nextOrder, out var fieldError))
                    return BadRequest(new { message = fieldError });
                if (schema.Ordered && nextOrder != current?.Order && rows.Any(row => row.Order == nextOrder))
                    return Conflict(new { message = "该排序号已被使用。" });
                if (schema == Overrides && !await HasOrder(connection, transaction, Columns.Name, binding.FuncId, nextOrder!.Value, ct))
                    return Conflict(new { message = "列覆盖必须对应一个现有默认列的排序号。" });
                var names = string.Join(", ", schema.Fields.Select(field => $"[{field.Name}]"));
                var args = string.Join(", ", schema.Fields.Select(field => "@" + field.Name));
                var updates = string.Join(", ", schema.Fields.Select(field => $"[{field.Name}]=@{field.Name}"));
                command.Parameters.Add("@sysid", SqlDbType.Int).Value = system;
                command.CommandText = current is null
                    ? $"INSERT dbo.{schema.Name} (funcid,sysid,{names}) VALUES (@funcid,@sysid,{args})"
                    : $"UPDATE dbo.{schema.Name} SET {updates} WHERE funcid=@funcid {key}";
                if (current?.Order is int previous && previous != nextOrder &&
                    await HasDependent(connection, transaction, schema, binding.FuncId, previous, ct))
                    return Conflict(new { message = DependencyMessage(schema) });
            }

            if (action == "delete" && current?.Order is int deleted &&
                await HasDependent(connection, transaction, schema, binding.FuncId, deleted, ct))
                return Conflict(new { message = DependencyMessage(schema) });

            await command.ExecuteNonQueryAsync(ct);
            transaction.Commit();
            return Json(new { saved = true });
        }
        catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627)
        {
            return Conflict(new { message = "数据库配置发生冲突，请重新加载后重试。" });
        }
        catch (SqlException ex)
        {
            logger.LogError(ex, "保存表格配置失败。页面 {PageNumber}", number);
            return StatusCode(500, new { message = "保存未确认，请重新加载后检查配置。" });
        }
    }

    private static async Task<Binding?> ReadBinding(SqlConnection connection, SqlTransaction transaction, int systemId,
        string number, string controlId, CancellationToken ct)
    {
        using var command = Command(connection, transaction, """
            SELECT c.ctrl,c.label,c.ctype,c.sql,p.title,c.property
            FROM dbo.sys_z_control c JOIN dbo.sys_z_container p ON p.mcid=c.mcid
            WHERE p.sysid=@system AND p.mcid=@page AND c.cid=@control AND c.ctype IN (100,101)
            """);
        command.Parameters.Add("@system", SqlDbType.Int).Value = systemId;
        command.Parameters.Add("@page", SqlDbType.NVarChar, 128).Value = number;
        command.Parameters.Add("@control", SqlDbType.NVarChar, 128).Value = controlId;
        using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetString(0), reader.GetString(1), decimal.ToInt32(reader.GetDecimal(2)),
                reader.GetString(3).Trim(), reader.GetString(4), reader.GetString(5)) : null;
    }

    private static async Task<List<ConfigRow>> ReadRows(SqlConnection connection, SqlTransaction transaction, Schema schema,
        string funcId, CancellationToken ct, bool forWrite = false)
    {
        var names = string.Join(", ", schema.Fields.Select(field => $"[{field.Name}]"));
        var hint = forWrite ? "WITH (UPDLOCK)" : "";
        var order = schema.Ordered ? "ORDER BY orderno" : "";
        using var command = Command(connection, transaction,
            $"SELECT sysid, {names} FROM dbo.{schema.Name} {hint} WHERE funcid=@funcid {order}", funcId);
        using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<ConfigRow>();
        while (await reader.ReadAsync(ct))
        {
            var systemId = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            var values = new Dictionary<string, string>();
            foreach (var (field, index) in schema.Fields.Select((field, index) => (field, index)))
            {
                var value = reader.GetValue(index + 1);
                values.Add(field.Name, value is bool bit ? (bit ? "1" : "0")
                    : Convert.ToString(value, CultureInfo.InvariantCulture)!);
            }
            var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { systemId, values })));
            rows.Add(new(schema.Ordered ? reader.GetInt32(1) : null, systemId, values, version));
        }
        return rows;
    }

    private static bool AddValues(SqlCommand command, Schema schema, Dictionary<string, string?>? values,
        out int? order, out string message)
    {
        order = null;
        foreach (var field in schema.Fields)
        {
            message = $"字段 {field.Name} 的值无效、过长或包含无法保存的字符。";
            if (values is null || !values.TryGetValue(field.Name, out var value) || value is null) return false;
            if (field.Type == SqlDbType.NVarChar)
            {
                if (schema == Filters && field.Name is "sfield" or "title" && string.IsNullOrWhiteSpace(value)) return false;
                try
                {
                    var bytes = ChineseEncoding.GetBytes(value);
                    if ((field.Size > 0 && bytes.Length > field.Size) || ChineseEncoding.GetString(bytes) != value ||
                        value.Contains('\0')) return false;
                }
                catch (EncoderFallbackException) { return false; }
                command.Parameters.Add("@" + field.Name, field.Type, field.Size).Value = value;
                continue;
            }
            if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var numeric) ||
                !Fits(field.Type, numeric)) return false;
            if ((field.Name is "pagesize" or "width" && numeric < 0) ||
                (field.Name is "rowno" or "rowspan" or "colspan" && numeric < 1)) return false;
            if (field.Name == "orderno") order = (int)numeric;
            var parameter = command.Parameters.Add("@" + field.Name, field.Type);
            parameter.Value = field.Type switch
            {
                SqlDbType.Bit => numeric == 1, SqlDbType.SmallInt => (short)numeric,
                SqlDbType.Int => (int)numeric, _ => (decimal)numeric
            };
            if (field.Type == SqlDbType.Decimal) parameter.Precision = 18;
        }
        message = "";
        return true;
    }

    private static bool Fits(SqlDbType type, long value) => type switch
    {
        SqlDbType.Bit => value is 0 or 1,
        SqlDbType.SmallInt => value is >= short.MinValue and <= short.MaxValue,
        SqlDbType.Int => value is >= int.MinValue and <= int.MaxValue,
        _ => value is >= -999999999999999999 and <= 999999999999999999
    };

    private static Task<bool> HasDependent(SqlConnection conn, SqlTransaction tx, Schema schema, string funcId, int order,
        CancellationToken ct) => schema == Columns || schema == Filters
        ? HasOrder(conn, tx, schema == Columns ? Overrides.Name : "sys_z_tablefilterset", funcId, order, ct)
        : Task.FromResult(false);

    private static string DependencyMessage(Schema schema) => schema == Columns
        ? "此排序号有列覆盖，请先移除对应覆盖。"
        : "此筛选项有用户保存的条件，可以停用筛选项以保留这些条件。";

    private static async Task<bool> HasOrder(SqlConnection conn, SqlTransaction tx, string table, string funcId, int order,
        CancellationToken ct)
    {
        using var command = Command(conn, tx,
            $"SELECT 1 WHERE EXISTS(SELECT 1 FROM dbo.{table} WHERE funcid=@funcid AND orderno=@order)", funcId);
        command.Parameters.Add("@order", SqlDbType.Int).Value = order;
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private static SqlCommand Command(SqlConnection conn, SqlTransaction tx, string sql, string? funcId = null)
    {
        var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.CommandTimeout = 10;
        if (funcId is not null) command.Parameters.Add("@funcid", SqlDbType.VarChar, 64).Value = funcId;
        return command;
    }

    private static bool ValidContext(int? systemId, string? number, string? controlId) =>
        systemId is not null && number is { Length: > 0 and <= 128 } && controlId is { Length: > 0 and <= 128 };

    private static Encoding GetEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static Dictionary<string, string> Defaults(Schema schema) =>
        schema.Fields.ToDictionary(field => field.Name, field => field.Default);

    private sealed record Field(string Name, SqlDbType Type = SqlDbType.NVarChar, string Default = "", int Size = 0);
    private sealed record Schema(string Name, bool Ordered, Field[] Fields);
    private sealed record Binding(string Name, string Label, int Type, string FuncId, string PageTitle, string Property);
    private sealed record ConfigRow(int? Order, int SystemId, Dictionary<string, string> Values, string Version);
}

public sealed record TableChange(string? Section, string? Action, string? FuncId, int? Order, string? Version,
    Dictionary<string, string?>? Values);
