using SimApi.Models;

namespace YuYou.Gateway.Models;

/// <summary>一次串流的全部参数，存成一条能再用的预设。</summary>
public class PresetEntity : SimApiBaseModel
{
    /// <summary>Who made it. Presets are per user: a full-access admin's 4K/120
    /// profile is not a sensible default for someone on a laptop.</summary>
    public string UserId { get; set; } = "";

    public string Name { get; set; } = "";

    public string Codec { get; set; } = "";
    public int Height { get; set; }
    public int Fps { get; set; }
    public int BitrateKbps { get; set; } = 20000;
    public bool Hdr { get; set; }

    /// <summary>fit 或 fill：整幅显示还是铺满裁切。</summary>
    public string Scale { get; set; } = "fit";

    /// <summary>选中没启用的屏时怎么接上桌面：off / extend / only。</summary>
    public string VirtualDisplay { get; set; } = "extend";

    public string StartCommand { get; set; } = "";
    public string StopCommand { get; set; } = "";
}
