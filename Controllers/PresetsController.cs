using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SimApi.Attributes;
using SimApi.Controllers;
using static SimApi.Helpers.SimApiError;

namespace YuYou.Gateway.Controllers;

/// <summary>
/// 串流预设：把"这一次串流"的整套参数存下来反复用。
///
/// 按用户存，不共享：预设描述的是观看者的口味（他的带宽、他的屏幕、他玩什么），
/// 不是机器的属性——机器的属性在节点配置里。
/// </summary>
[Route("api/presets")]
[SimApiAuth]
public class PresetsController(YuyouDb db) : GatewayControllerBase
{
    [HttpPost("list")]
    [SimApiDoc("预设", "预设列表")]
    public async Task<PresetItem[]> List()
    {
        var rows = await db.Presets.Where(p => p.UserId == LoginInfo.Id)
                                   .OrderBy(p => p.Name)
                                   .ToArrayAsync();
        return rows.Select(ToItem).ToArray();
    }

    /// <summary>id 为空就是新建，否则改自己那条。</summary>
    [HttpPost("save")]
    [SimApiDoc("预设", "保存预设")]
    public async Task<PresetItem> Save([FromBody] SavePresetRequest request)
    {
        var name = (request.Name ?? "").Trim();
        ErrorWhen(string.IsNullOrEmpty(name), 400, "预设要有名字");

        PresetEntity? row = null;
        if (!string.IsNullOrEmpty(request.Id))
        {
            row = await db.Presets.FirstOrDefaultAsync(p => p.Id == request.Id && p.UserId == LoginInfo.Id);
            ErrorWhenNull(row, 404, "预设不存在");
        }

        row ??= new PresetEntity { UserId = LoginInfo.Id };
        row.Name = name;
        row.Codec = request.Codec ?? "";
        row.Height = request.Height;
        row.Fps = request.Fps;
        row.BitrateKbps = request.BitrateKbps <= 0 ? 20000 : request.BitrateKbps;
        row.Hdr = request.Hdr;
        row.Scale = string.IsNullOrEmpty(request.Scale) ? "fit" : request.Scale!;
        row.VirtualDisplay = string.IsNullOrEmpty(request.VirtualDisplay) ? "extend" : request.VirtualDisplay!;
        row.StartCommand = request.StartCommand ?? "";
        row.StopCommand = request.StopCommand ?? "";

        if (string.IsNullOrEmpty(request.Id)) db.Presets.Add(row);
        await db.SaveChangesAsync();

        return ToItem(row);
    }

    [HttpPost("delete")]
    [SimApiDoc("预设", "删除预设")]
    public async Task<bool> Delete([FromBody] PresetRefRequest request)
    {
        var row = await db.Presets.FirstOrDefaultAsync(p => p.Id == request.Id && p.UserId == LoginInfo.Id);
        if (row is null) return true;

        db.Presets.Remove(row);
        await db.SaveChangesAsync();
        return true;
    }

    private static PresetItem ToItem(PresetEntity row) => new()
    {
        Id = row.Id,
        Name = row.Name,
        Codec = row.Codec,
        Height = row.Height,
        Fps = row.Fps,
        BitrateKbps = row.BitrateKbps,
        Hdr = row.Hdr,
        Scale = row.Scale,
        VirtualDisplay = row.VirtualDisplay,
        StartCommand = row.StartCommand,
        StopCommand = row.StopCommand,
    };
}

public class PresetItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Codec { get; set; } = "";
    public int Height { get; set; }
    public int Fps { get; set; }
    public int BitrateKbps { get; set; }
    public bool Hdr { get; set; }
    public string Scale { get; set; } = "fit";
    public string VirtualDisplay { get; set; } = "extend";
    public string StartCommand { get; set; } = "";
    public string StopCommand { get; set; } = "";
}

public class SavePresetRequest
{
    /// <summary>空 = 新建。</summary>
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Codec { get; set; }
    public int Height { get; set; }
    public int Fps { get; set; }
    public int BitrateKbps { get; set; }
    public bool Hdr { get; set; }
    public string? Scale { get; set; }
    public string? VirtualDisplay { get; set; }
    public string? StartCommand { get; set; }
    public string? StopCommand { get; set; }
}

public class PresetRefRequest
{
    public string Id { get; set; } = "";
}
