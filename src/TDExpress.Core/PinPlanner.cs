namespace TDExpress.Core;

/// <summary>一个顶层端口（向量已按位展开）对应的板上信号与管脚。BoardSignal 为 null 表示板子上没有同名信号。</summary>
public sealed record PinAssignment(string Port, string Direction, string? BoardSignal, string? Location)
{
    public bool IsMapped => BoardSignal is not null;
}

public static class PinPlanner
{
    /// <summary>
    /// 给顶层端口分配引脚：端口名与板上信号同名（不分大小写）就自动对上。
    /// 对不上的不写进约束，TD 会随机分到空闲管脚（界面会标黄提醒）。
    /// </summary>
    public static List<PinAssignment> Plan(HdlUnit top, BoardPinTable board) =>
        top.Ports
            .SelectMany(port => port.ConstraintNames.Select(name =>
                new PinAssignment(name, port.Direction, board.Find(name)?.Name, board.Find(name)?.Location)))
            .ToList();

    public static string BuildAdc(IEnumerable<PinAssignment> pins) =>
        BoardPinTable.BuildAdc(pins.Where(p => p.IsMapped && p.Location is not null).Select(p => (p.Port, p.Location!)));
}
