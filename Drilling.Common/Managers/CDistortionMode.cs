using System.IO;

namespace Drilling.Common.Managers;

public static class CDistortionMode
{
    public const string SettingKey = "DISTORTION_MODE";
    public const string MapId = "PROCESS_DISTORTION_MODE";
    public const int Address = 0x80BE;
    public const int Ips = 1;
    public const int Sdc = 2;
    public const string Description = "1 = IPS (mm) 기본값 / 2 = SDC (pixel) 설정 전용. SDC 보정 알고리즘은 아직 지원하지 않습니다.";

    public static int Read(IEnumerable<ST_SYSTEM_PARAMETER> options)
    {
        var row = options.SingleOrDefault(p => p.Key.Equals(SettingKey, StringComparison.OrdinalIgnoreCase));
        if (row is null) return Ips; // Settings created before 12.23.2.
        return row.Value.Trim() switch
        {
            "1" => Ips,
            "2" => Sdc,
            _ => throw new InvalidDataException("Setting > ALIGN > Distortion Mode는 1 (IPS) 또는 2 (SDC)만 가능합니다.")
        };
    }

    public static void RequireIps(int mode)
    {
        if (mode != Ips)
            throw new InvalidOperationException(mode == Sdc
                ? "SDC (pixel)는 설정 전용입니다. 보정 알고리즘이 지원되지 않아 측정 및 보정에 사용할 수 없습니다."
                : "Distortion Mode를 확인하세요. IPS (mm) 측정 준비가 필요합니다.");
    }
}
