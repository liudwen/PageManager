using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace PageManager.Controllers;

[Route("PageManager/structure")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PageStructureController(PageManagerSettings settings, ILogger<PageStructureController> logger) : Controller
{
    private static readonly ItemType Layout = new("sys_z_layout", "layid", "parentid", "orderno",
    [
        new("parentid", 128, "0"), new("orderno", 0, "10"), new("position", 0, "0", true),
        new("caption", 128), new("split", 0, "1", true), new("toggle", 0, "1", true),
        new("style", 512), new("splitstyle", 512), new("property", 1024)
    ]);

    private static readonly ItemType ControlItem = new("sys_z_control", "cid", "layid", "orderid",
    [
        new("layid", 128, "0"), new("orderid", 128, "010"), new("ctype", 0, "1"),
        new("ctrl", 128), new("label", 128), new("field", 128), new("width", 128, "100%"),
        new("labelwidth", 128, "80px"), new("inputwidth", 128, "0px"), new("inputheight", 128, "0px"),
        new("entityid", 128, "0"), new("colid", 128, "0"), new("alias", 128), new("refctrl", 128),
        new("issave", 0, "1", true), new("verify", 128), new("value", 128), new("property", 1024),
        new("html", -1), new("sql", -1), new("initjs", -1), new("onchange", 512), new("onkeyup", 512), new("memo", 128)
    ]);

    private static readonly Regex PageNumber = new(@"\A[A-Za-z0-9_-]{1,128}\z");
    private static readonly Regex SafeName = new(@"\A[A-Za-z_][A-Za-z0-9_]*\z");
    private static readonly Regex TableCellName = new(@"\AR([1-9][0-9]*)C([1-9][0-9]*)\z", RegexOptions.IgnoreCase);
    private static readonly Encoding PageEncoding = GetPageEncoding();
    private const long MinLayoutOrder = -999999999999999999;
    private const string TabResourcePath = "/controls/tabpanel.js";
    private const string LegacyTabResourcePath = "/Content/Controls/js/TabPanel.js";

    [HttpGet("")]
    public IActionResult Index(int? systemId, string? number) =>
        ValidPage(systemId, number) ? View() : BadRequest("系统或页面编号无效。");

    [HttpGet("data")]
    public async Task<IActionResult> Read(int? systemId, string? number, CancellationToken cancellationToken)
    {
        if (systemId is null || number is null || !ValidPage(systemId, number))
            return BadRequest(new { message = "系统或页面编号无效。" });

        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
            var page = await ReadPage(connection, transaction, systemId.Value, number, cancellationToken);
            transaction.Commit();
            if (page is null) return NotFound(new { message = "页面已不存在。" });
            return Json(new
            {
                page.Title, page.Layouts, page.Controls,
                defaults = new { layout = Defaults(Layout), control = Defaults(ControlItem) }
            });
        }
        catch (SqlException ex)
        {
            logger.LogWarning(ex, "读取页面结构失败。页面 {PageNumber}", number);
            return StatusCode(503, new { message = "页面配置库暂时未响应，请重新加载。" });
        }
    }

    [HttpPost("data")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(int? systemId, string? number, [FromBody] StructureChange? change,
        CancellationToken cancellationToken)
    {
        if (systemId is null || number is null || !ValidPage(systemId, number) || change is null || !ModelState.IsValid)
            return BadRequest(new { message = "请核对系统、页面和提交的配置。" });

        var type = change.Kind switch { "layout" => Layout, "control" => ControlItem, _ => null };
        if (type is null || change.Action is not ("save" or "delete" or "default-tab") ||
            (change.Id is { Length: > 128 }))
            return BadRequest(new { message = "配置项编号或操作无效。" });

        try
        {
            await using var connection = new SqlConnection(settings.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
            // Acquire a single lock for the page before checking parents and writing either table.
            var page = await ReadPage(connection, transaction, systemId.Value, number, cancellationToken, true);
            if (page is null) return NotFound(new { message = "页面已不存在。" });
            var items = type == Layout ? page.Layouts : page.Controls;
            var existing = change.Id is null ? null : items.FirstOrDefault(item => Equal(item.Id, change.Id));
            if (change.Id is not null && (existing is null || existing.Version != change.Version))
                return Conflict(new { message = "配置已被其他操作修改或删除，请重新打开此项后再编辑。" });

            if (change.Action == "default-tab")
            {
                if (type != Layout || !IsTab(existing))
                    return BadRequest(new { message = "请选择已保存的标签页。" });
                await SetDefaultTab(connection, transaction, number, existing!.Values["parentid"], existing.Id, cancellationToken);
                await EnsureTabResource(connection, transaction, number, systemId.Value, cancellationToken);
                transaction.Commit();
                return Json(new { id = existing.Id });
            }

            if (change.Action == "delete")
            {
                if (existing is null) return BadRequest(new { message = "请选择需要删除的配置项。" });
                if (HasDependents(page, type, existing))
                    return Conflict(new { message = "此项仍有子项或关联控件，请先调整这些依赖。" });

                using var delete = CreateCommand(connection, transaction, number,
                    $"DELETE FROM dbo.{type.Table} WHERE mcid=@number AND {type.Key}=@id");
                delete.Parameters.Add("@id", SqlDbType.VarChar, 128).Value = existing.Id;
                await delete.ExecuteNonQueryAsync(cancellationToken);
                if (type == Layout && IsTab(existing) && existing.Values["split"] == "1")
                    await EnsureGroupDefault(connection, transaction, number, existing.Values["parentid"], cancellationToken);
                transaction.Commit();
                return Json(new { id = existing.Id });
            }

            var id = existing?.Id ?? $"{(type == Layout ? "L" : "C")}_{Guid.NewGuid():N}";
            var submitted = change.Values;
            if (type == ControlItem && existing is null && submitted is not null)
            {
                if (!submitted.TryGetValue("ctrl", out var controlName) || string.IsNullOrWhiteSpace(controlName))
                    submitted["ctrl"] = "c_" + id;
                if (!submitted.TryGetValue("layid", out var owner) || string.IsNullOrWhiteSpace(owner))
                    submitted["layid"] = "0";
            }

            if (submitted is null || !TryGetValues(type, submitted, out var values, out var parameters))
                return BadRequest(new { message = "有字段格式无效、超过数据库长度限制，或包含无法保存的字符。" });

            var initializeRootTabs = type == Layout && existing is null && values["position"] == "-1" &&
                values["parentid"] == "0" && page.Layouts.Count == 0 &&
                page.Controls.Any(item => Equal(item.Values["layid"], "0"));
            if (change.InitializeRootTabs && !initializeRootTabs)
                return Conflict(new { message = "页面根层结构已变化，请重新加载后再新建标签页。" });

            if (type == Layout && existing is not null && RequiresNestedTabGroup(page, existing, values))
            {
                var (tabId, created) = await OpenOrWrapTabGroup(connection, transaction, page, number, existing,
                    values["caption"], cancellationToken);
                await EnsureTabResource(connection, transaction, number, systemId.Value, cancellationToken);
                transaction.Commit();
                return Json(new { id = tabId, tabConversion = created ? "created" : "existing" });
            }

            var validation = ValidatePlacement(page, type, existing, values, initializeRootTabs);
            if (validation is not null) return BadRequest(new { message = validation });

            if (initializeRootTabs)
            {
                var order = long.Parse(values["orderno"], CultureInfo.InvariantCulture);
                if (order == MinLayoutOrder)
                {
                    order++;
                    parameters.Single(parameter => parameter.ParameterName == "@orderno").Value = (decimal)order;
                }
                await MoveRootControlsIntoDefaultTab(connection, transaction, number, systemId.Value, order - 1, cancellationToken);
                values["split"] = "0";
                parameters.Single(parameter => parameter.ParameterName == "@split").Value = (short)0;
            }

            var columns = string.Join(", ", type.Fields.Select(field => $"[{field.Name}]"));
            var arguments = string.Join(", ", type.Fields.Select(field => "@" + field.Name));
            var assignments = string.Join(", ", type.Fields.Select(field => $"[{field.Name}]=@{field.Name}"));
            var sql = existing is null
                ? $"INSERT INTO dbo.{type.Table} ({type.Key}, mcid, sysid, {columns}) VALUES (@id, @number, @systemId, {arguments})"
                : $"UPDATE dbo.{type.Table} SET {assignments} WHERE mcid=@number AND {type.Key}=@id";
            using var save = CreateCommand(connection, transaction, number, sql);
            save.Parameters.Add("@id", SqlDbType.VarChar, 128).Value = id;
            save.Parameters.Add("@systemId", SqlDbType.Int).Value = systemId.Value;
            save.Parameters.AddRange(parameters.ToArray());
            await save.ExecuteNonQueryAsync(cancellationToken);
            if (type == Layout)
            {
                var remainsInTabGroup = IsTab(existing) && values["position"] == "-1" &&
                    Equal(existing!.Values["parentid"], values["parentid"]);
                if (values["position"] == "-1")
                {
                    var parent = values["parentid"];
                    if (values["split"] == "1" && (!remainsInTabGroup || existing!.Values["split"] != "1"))
                        await SetDefaultTab(connection, transaction, number, parent, id, cancellationToken);
                    else if (!remainsInTabGroup)
                        await EnsureGroupDefault(connection, transaction, number, parent, cancellationToken);
                    await EnsureTabResource(connection, transaction, number, systemId.Value, cancellationToken);
                }
                if (IsTab(existing) && !remainsInTabGroup && existing!.Values["split"] == "1")
                    await EnsureGroupDefault(connection, transaction, number, existing.Values["parentid"], cancellationToken);
            }
            transaction.Commit();
            return Json(new { id, tabConversion = initializeRootTabs ? "root-tabs" : null });
        }
        catch (SqlException ex) when (ex.Number is 1205 or 2601 or 2627)
        {
            return Conflict(new { message = "数据库配置发生冲突，请重新加载后再试。" });
        }
        catch (SqlException ex)
        {
            logger.LogError(ex, "保存页面结构失败。页面 {PageNumber}", number);
            return StatusCode(500, new { message = "保存失败，请重新加载页面结构后确认。" });
        }
    }

    private static bool IsTab(StructureItem? item) => item?.Values["position"] == "-1";

    private static async Task MoveRootControlsIntoDefaultTab(SqlConnection connection, SqlTransaction transaction,
        string number, int systemId, long order, CancellationToken ct)
    {
        using var command = CreateCommand(connection, transaction, number, """
            INSERT dbo.sys_z_layout (layid,mcid,sysid,orderno,position,caption,parentid,split)
            VALUES (@tab,@number,@systemId,@order,-1,@caption,'0',1);
            UPDATE dbo.sys_z_control SET layid=@tab WHERE mcid=@number AND layid='0';
            """);
        command.Parameters.Add("@tab", SqlDbType.VarChar, 128).Value = $"L_{Guid.NewGuid():N}";
        command.Parameters.Add("@systemId", SqlDbType.Int).Value = systemId;
        command.Parameters.Add(new SqlParameter("@order", SqlDbType.Decimal) { Precision = 18, Value = (decimal)order });
        command.Parameters.Add("@caption", SqlDbType.NVarChar, 128).Value = "原页面内容";
        await command.ExecuteNonQueryAsync(ct);
    }

    private static bool RequiresNestedTabGroup(StructurePage page, StructureItem existing, Dictionary<string, string> values) =>
        !IsTab(existing) && values["position"] == "-1" && Equal(values["parentid"], existing.Values["parentid"]) &&
        page.Layouts.Any(item => !Equal(item.Id, existing.Id) && !IsTab(item) &&
            Equal(item.Values["parentid"], existing.Values["parentid"]));

    private static async Task<(string TabId, bool Created)> OpenOrWrapTabGroup(SqlConnection connection,
        SqlTransaction transaction, StructurePage page, string number, StructureItem region, string caption,
        CancellationToken ct)
    {
        var children = page.Layouts.Where(item => Equal(item.Values["parentid"], region.Id)).ToArray();
        if (children.Length > 0 && children.All(IsTab))
        {
            var active = children.FirstOrDefault(item => item.Values["split"] == "1") ?? children[0];
            await EnsureGroupDefault(connection, transaction, number, region.Id, ct);
            return (active.Id, false);
        }

        var tabId = $"L_{Guid.NewGuid():N}";
        using var command = CreateCommand(connection, transaction, number, """
            UPDATE dbo.sys_z_layout SET parentid=@tab WHERE mcid=@number AND parentid=@region;
            UPDATE dbo.sys_z_control SET layid=@tab WHERE mcid=@number AND layid=@region;
            INSERT dbo.sys_z_layout (layid,mcid,sysid,orderno,position,caption,parentid,split)
            SELECT @tab,mcid,sysid,10,-1,@caption,layid,1
            FROM dbo.sys_z_layout WHERE mcid=@number AND layid=@region;
            """);
        command.Parameters.Add("@tab", SqlDbType.VarChar, 128).Value = tabId;
        command.Parameters.Add("@region", SqlDbType.VarChar, 128).Value = region.Id;
        command.Parameters.Add("@caption", SqlDbType.NVarChar, 128).Value =
            string.IsNullOrWhiteSpace(caption) ? "标签页 1" : caption;
        await command.ExecuteNonQueryAsync(ct);
        return (tabId, true);
    }

    private static async Task SetDefaultTab(SqlConnection connection, SqlTransaction transaction, string number,
        string parent, string id, CancellationToken ct)
    {
        using var command = CreateCommand(connection, transaction, number, """
            UPDATE dbo.sys_z_layout SET split=CASE WHEN layid=@id THEN 1 ELSE 0 END
            WHERE mcid=@number AND parentid=@parent AND position=-1;
            """);
        command.Parameters.Add("@parent", SqlDbType.VarChar, 128).Value = parent;
        command.Parameters.Add("@id", SqlDbType.VarChar, 128).Value = id;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task EnsureGroupDefault(SqlConnection connection, SqlTransaction transaction, string number,
        string parent, CancellationToken ct)
    {
        using var command = CreateCommand(connection, transaction, number, """
            IF NOT EXISTS (SELECT 1 FROM dbo.sys_z_layout WHERE mcid=@number AND parentid=@parent AND position=-1 AND split=1)
            BEGIN
                WITH firstTab AS (
                    SELECT TOP (1) split FROM dbo.sys_z_layout
                    WHERE mcid=@number AND parentid=@parent AND position=-1 ORDER BY orderno,layid
                )
                UPDATE firstTab SET split=1;
            END
            """);
        command.Parameters.Add("@parent", SqlDbType.VarChar, 128).Value = parent;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task EnsureTabResource(SqlConnection connection, SqlTransaction transaction, string number,
        int systemId, CancellationToken ct)
    {
        using var command = CreateCommand(connection, transaction, number, """
            IF NOT EXISTS (
                SELECT 1 FROM dbo.sys_z_containerext
                WHERE mcid=@number AND exttype=1 AND extpath IN (@path,@legacy) AND inhead=1
            )
            BEGIN
                WITH existingResource AS (
                    SELECT TOP (1) inhead FROM dbo.sys_z_containerext
                    WHERE mcid=@number AND exttype=1 AND extpath IN (@path,@legacy) ORDER BY extid
                )
                UPDATE existingResource SET inhead=1;
                IF @@ROWCOUNT=0
                    INSERT dbo.sys_z_containerext(extid,mcid,sysid,exttype,extpath,inhead)
                    VALUES(@id,@number,@systemId,1,@path,1);
            END
            """);
        command.Parameters.Add("@id", SqlDbType.VarChar, 128).Value = $"R_TabPanel_{Guid.NewGuid():N}";
        command.Parameters.Add("@systemId", SqlDbType.Int).Value = systemId;
        command.Parameters.Add("@path", SqlDbType.VarChar, 256).Value = TabResourcePath;
        command.Parameters.Add("@legacy", SqlDbType.VarChar, 256).Value = LegacyTabResourcePath;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<StructurePage?> ReadPage(SqlConnection connection, SqlTransaction transaction,
        int systemId, string number, CancellationToken cancellationToken, bool forWrite = false)
    {
        var hint = forWrite ? "WITH (UPDLOCK)" : "";
        using var command = CreateCommand(connection, transaction, number, $"""
            SELECT title FROM dbo.sys_z_container {hint} WHERE sysid=@systemId AND mcid=@number;
            {SelectItems(Layout)}
            {SelectItems(ControlItem)}
            """);
        if (!forWrite) command.CommandTimeout = 10;
        command.Parameters.Add("@systemId", SqlDbType.Int).Value = systemId;
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var title = reader.GetString(0);
        await reader.NextResultAsync(cancellationToken);
        var layouts = await ReadItems(reader, Layout, cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        var controls = await ReadItems(reader, ControlItem, cancellationToken);
        return new(title, layouts, controls);
    }

    private static string SelectItems(ItemType type) =>
        $"SELECT {type.Key}, sysid, {string.Join(", ", type.Fields.Select(field => $"[{field.Name}]"))} " +
        $"FROM dbo.{type.Table} WHERE mcid=@number ORDER BY {type.Order}, {type.Key};";

    private static async Task<List<StructureItem>> ReadItems(SqlDataReader reader, ItemType type, CancellationToken cancellationToken)
    {
        var result = new List<StructureItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetString(0);
            var systemId = reader.GetInt32(1);
            var values = new Dictionary<string, string>();
            for (var index = 0; index < type.Fields.Length; index++)
                values.Add(type.Fields[index].Name, Convert.ToString(reader.GetValue(index + 2), CultureInfo.InvariantCulture)!);
            var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { id, systemId, values })));
            result.Add(new(id, values, version));
        }
        return result;
    }

    private static SqlCommand CreateCommand(SqlConnection connection, SqlTransaction transaction, string number, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.Add("@number", SqlDbType.VarChar, 128).Value = number;
        return command;
    }

    private static bool TryGetValues(ItemType type, Dictionary<string, string?> input,
        out Dictionary<string, string> values, out List<SqlParameter> parameters)
    {
        values = new();
        parameters = new();
        foreach (var field in type.Fields)
        {
            if (!input.TryGetValue(field.Name, out var value) || value is null) return false;
            if (field.Bytes == 0)
            {
                if (!long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var numeric) ||
                    numeric is < -999999999999999999 or > 999999999999999999 ||
                    (field.SmallInt && numeric is < short.MinValue or > short.MaxValue)) return false;
                value = numeric.ToString(CultureInfo.InvariantCulture);
                var parameter = new SqlParameter("@" + field.Name, field.SmallInt ? SqlDbType.SmallInt : SqlDbType.Decimal)
                    { Value = field.SmallInt ? (object)(short)numeric : (decimal)numeric };
                if (!field.SmallInt) parameter.Precision = 18;
                parameters.Add(parameter);
            }
            else
            {
                try
                {
                    var bytes = PageEncoding.GetBytes(value);
                    if ((field.Bytes > 0 && bytes.Length > field.Bytes) ||
                        PageEncoding.GetString(bytes) != value || value.Contains('\0')) return false;
                }
                catch (EncoderFallbackException) { return false; }
                parameters.Add(new SqlParameter("@" + field.Name, SqlDbType.NVarChar, field.Bytes) { Value = value });
            }
            values.Add(field.Name, value);
        }
        return true;
    }

    private static string? ValidatePlacement(StructurePage page, ItemType type, StructureItem? existing,
        Dictionary<string, string> values, bool initializeRootTabs)
    {
        var parent = values[type.Parent];
        var moved = existing is null || !Equal(parent, existing.Values[type.Parent]);
        if (type == Layout)
        {
            var position = values["position"];
            if (position == "-1")
            {
                if (string.IsNullOrWhiteSpace(values["caption"]) && !IsTab(existing))
                    return "请输入标签页标题。";
                if (values["split"] is not ("0" or "1"))
                    return "请选择标签页的默认打开状态。";
                if (!moved && IsTab(existing) && existing!.Values["split"] == "1" && values["split"] == "0" &&
                    !page.Layouts.Any(item => !Equal(item.Id, existing.Id) && IsTab(item) &&
                        Equal(item.Values["parentid"], parent) && item.Values["split"] == "1"))
                    return "请先在同组的另一个标签页设为默认打开。";
            }
            if (moved || existing!.Values["position"] != position)
            {
                if (position is not ("-1" or "0" or "1" or "2" or "3" or "4"))
                    return "请选择有效的布局位置。";
                if (parent != "0" && !page.Layouts.Any(item => Equal(item.Id, parent)))
                    return "请选择本页面的父布局。";
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var ancestor = parent; ancestor != "0";)
                {
                    if (Equal(ancestor, existing?.Id) || !visited.Add(ancestor)) return "布局不能移入自身或其子布局。";
                    var item = page.Layouts.FirstOrDefault(candidate => Equal(candidate.Id, ancestor));
                    if (item is null) break;
                    ancestor = item.Values["parentid"];
                }
                if (moved && !initializeRootTabs && page.Controls.Any(item => Equal(item.Values["layid"], parent)))
                    return parent == "0" && page.Layouts.Count == 0
                        ? "页面根层已有控件。可点击「新建标签页」为原有内容创建标签组，或点击「新建控件」继续在页面根层添加控件。"
                        : "目标区域含有直接放置的控件，新增子布局会使这些控件无法显示。";
                var siblings = page.Layouts.Where(item => !Equal(item.Id, existing?.Id) && Equal(item.Values["parentid"], parent));
                if (siblings.Any(item => (item.Values["position"] == "-1") != (position == "-1")))
                    return "同一层级的标签页布局需使用相同布局模式。";
                if (position != "-1" && siblings.Any(item => item.Values["position"] == position))
                    return "目标层级的这个布局位置已被占用。";
            }
            return null;
        }

        var name = values["ctrl"];
        if (existing is null || !Equal(name, existing.Values["ctrl"]))
        {
            if (!SafeName.IsMatch(name)) return "控件名称须以字母或下划线开头，并仅包含字母、数字和下划线。";
            if (page.Controls.Any(item => !Equal(item.Id, existing?.Id) && Equal(item.Values["ctrl"], name)))
                return "本页面已有同名控件。";
            if (existing is not null && existing.Values["ctrl"].Length > 0 &&
                page.Controls.Any(item => !Equal(item.Id, existing.Id) && Equal(item.Values["refctrl"], existing.Values["ctrl"])))
                return "还有其他控件引用此名称，请先调整引用关系。";
        }
        if (string.IsNullOrWhiteSpace(values["orderid"])) return "请输入控件排序号。";
        if (existing is not null && existing.Values["ctype"] != values["ctype"] && HasDependents(page, type, existing))
            return "控件还有子项或关联控件，请先调整这些依赖再变更类型。";
        if (values["ctype"] == "110" &&
            (existing is null || existing.Values["ctype"] != "110" || existing.Values["initjs"] != values["initjs"]))
        {
            if (!TryCellDimensions(values["initjs"], out var rows, out var columns))
                return "表格单元格的初始化参数须为正整数行数、列数，例如 2,3。";
            if (existing is not null && page.Controls.Any(item => IsCellOf(existing.Id, item.Values["layid"]) &&
                !CellFits(existing.Id, item.Values["layid"], rows, columns)))
                return "新的行列范围会移除有控件的单元格，请先移动这些控件。";
        }
        if (!moved) return null;
        if (page.Layouts.Any(item => Equal(item.Values["parentid"], parent)))
            return "此区域包含子布局，请将控件放入一个末级区域。";
        if (parent == "0" || page.Layouts.Any(item => Equal(item.Id, parent))) return null;

        var owner = page.Controls.FirstOrDefault(item => ContainsControl(item, parent));
        if (owner is null) return "请选择本页面的布局、容器控件或单元格。";
        var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (owner is not null)
        {
            if (Equal(owner.Id, existing?.Id) || !ancestors.Add(owner.Id)) return "控件不能移入自身或其子控件。";
            var parentId = owner.Values["layid"];
            owner = page.Controls.FirstOrDefault(item => ContainsControl(item, parentId));
        }
        return null;
    }

    private static bool ContainsControl(StructureItem owner, string parent) =>
        (owner.Values["ctype"] is "107" or "108" or "109" && Equal(owner.Id, parent)) ||
        (owner.Values["ctype"] == "110" && IsCellOf(owner.Id, parent) &&
         TryCellDimensions(owner.Values["initjs"], out var rows, out var columns) &&
         CellFits(owner.Id, parent, rows, columns));

    private static bool HasDependents(StructurePage page, ItemType type, StructureItem item) =>
        type == Layout
            ? page.Layouts.Any(child => Equal(child.Values["parentid"], item.Id)) ||
              page.Controls.Any(child => Equal(child.Values["layid"], item.Id))
            : page.Controls.Any(child => !Equal(child.Id, item.Id) &&
                (Equal(child.Values["layid"], item.Id) || IsCellOf(item.Id, child.Values["layid"]) ||
                 (item.Values["ctrl"].Length > 0 && Equal(child.Values["refctrl"], item.Values["ctrl"]))));

    private static bool IsCellOf(string id, string value) =>
        value.StartsWith(id + "_", StringComparison.OrdinalIgnoreCase) &&
        TableCellName.IsMatch(value[(id.Length + 1)..]);

    private static bool TryCellDimensions(string value, out int rows, out int columns)
    {
        rows = columns = 1;
        var parts = value.Split(',');
        return parts.Length == 1 ||
            (int.TryParse(parts[0], out rows) && rows > 0 && int.TryParse(parts[1], out columns) && columns > 0);
    }

    private static bool CellFits(string id, string value, int rows, int columns)
    {
        var match = TableCellName.Match(value[(id.Length + 1)..]);
        return int.TryParse(match.Groups[1].Value, out var row) && row <= rows &&
            int.TryParse(match.Groups[2].Value, out var column) && column <= columns;
    }

    private static bool ValidPage(int? systemId, string? number) =>
        systemId is not null && number is not null && PageNumber.IsMatch(number);

    private static bool Equal(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);
    private static Dictionary<string, string> Defaults(ItemType type) => type.Fields.ToDictionary(field => field.Name, field => field.Default);

    private static Encoding GetPageEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private sealed record Field(string Name, int Bytes, string Default = "", bool SmallInt = false);
    private sealed record ItemType(string Table, string Key, string Parent, string Order, Field[] Fields);
    private sealed record StructureItem(string Id, Dictionary<string, string> Values, string Version);
    private sealed record StructurePage(string Title, List<StructureItem> Layouts, List<StructureItem> Controls);
}

public sealed record StructureChange(string? Kind, string? Action, string? Id, string? Version,
    Dictionary<string, string?>? Values, bool InitializeRootTabs = false);
