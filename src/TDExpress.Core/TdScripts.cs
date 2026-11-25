using System.Text;
using System.Text.RegularExpressions;

namespace TDExpress.Core;

/// <summary>
/// 生成喂给 td_commands_prompt.exe 的 Tcl 脚本。
/// 每一步都包在 zc_step 里：TD 在 stdin 模式下一步出错不会自己停，会带着空模型继续跑到崩溃；
/// 包起来之后出错立即以退出码 3 结束，并且界面能靠 ZC> 标记知道当前跑到哪一步。
/// </summary>
public static class TdScripts
{
    public const string Sentinel = "ZC>";

    /// <summary>TD 步骤名 → 界面上的大阶段。</summary>
    public static PipelineStep StageOf(string tdStep, InputKind kind) => tdStep switch
    {
        "open" when kind == InputKind.Bitstream => PipelineStep.Download,
        "open" or "device" or "elaborate" or "adc" or "opt_rtl" or "opt_gate" or "legalize" => PipelineStep.Synthesis,
        "place" or "route" or "report" => PipelineStep.PlaceRoute,
        "bitgen" => PipelineStep.Bitgen,
        "download" => PipelineStep.Download,
        _ => PipelineStep.Synthesis,
    };

    private const string Prelude = """
        proc zc_step {name args} {
            puts "ZC>begin $name"
            flush stdout
            if {[catch {uplevel 1 $args} err]} {
                puts "ZC>fail $name"
                exit 3
            }
            puts "ZC>ok $name"
            flush stdout
        }

        """;

    private static readonly Regex IdentifierRe = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    public static string Synthesis(string top, string package, string db, bool hasAdc, bool download, int speed)
    {
        if (!IdentifierRe.IsMatch(top))
            throw new InvalidOperationException($"顶层名「{top}」不是合法的 HDL 标识符。");
        CheckToken(package);
        CheckToken(db);

        var sb = new StringBuilder(Prelude);
        Step(sb, "open", "open_project {design.prj}");
        Step(sb, "device", $"import_device {db} -package {package}");
        Step(sb, "elaborate", $"elaborate -top {{{top}}}");
        if (hasAdc) Step(sb, "adc", "read_adc {pins.adc}");
        Step(sb, "opt_rtl", "optimize_rtl");
        Step(sb, "opt_gate", "optimize_gate -maparea design_gate.area");
        Step(sb, "legalize", "legalize_phy_inst");
        Step(sb, "place", "place");
        Step(sb, "route", "route");
        Step(sb, "report", "report_area -io_info -file design_phy.area");
        Step(sb, "bitgen", "bitgen -bit design.bit");
        if (download) Step(sb, "download", "download -bit design.bit" + SpeedArg(speed));
        return sb.Append("exit 0\n").ToString();
    }

    public static string DownloadOnly(string package, string bitName, int speed)
    {
        CheckToken(package);
        CheckToken(bitName);

        var sb = new StringBuilder(Prelude);
        Step(sb, "open", $"create_project -family {BitHeader.Family(package)} -device {package} design .");
        Step(sb, "download", $"download -bit {bitName}" + SpeedArg(speed));
        return sb.Append("exit 0\n").ToString();
    }

    /// <summary>TD 自己的 run 目录里那个 design.prj：只列源文件、约束、顶层和芯片。</summary>
    public static string ProjectXml(IEnumerable<string> files, string top, string package, bool hasAdc)
    {
        CheckToken(package);
        if (!IdentifierRe.IsMatch(top))
            throw new InvalidOperationException($"顶层名「{top}」不是合法的 HDL 标识符。");

        var vhdl = new StringBuilder();
        var verilog = new StringBuilder();
        int nv = 0, ns = 0;
        foreach (var f in files)
        {
            bool isVhdl = f.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".vhdl", StringComparison.OrdinalIgnoreCase);
            var entry = Entry(f, isVhdl ? ++nv : ++ns, "design_1");
            (isVhdl ? vhdl : verilog).Append(entry);
        }
        var adc = hasAdc ? Entry("pins.adc", 1, "constraint_1") : "";
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <Project Version="3" Minor="2" RunTime="{DateTime.Now:yyyy-MM-ddTHH:mm:ss.ffffff}">
                <Project_Created_Time></Project_Created_Time>
                <TD_Version>5.6.71036</TD_Version>
                <Name>design</Name>
                <HardWare>
                    <Family>{BitHeader.Family(package)}</Family>
                    <Device>{package}</Device>
                    <Speed></Speed>
                </HardWare>
                <Source_Files>
                    <VHDL>
            {vhdl}        </VHDL>
                    <Verilog>
            {verilog}        </Verilog>
                    <ADC_FILE>
            {adc}        </ADC_FILE>
                </Source_Files>
                <FileSets>
                    <FileSet Name="design_1" Type="DesignFiles">
                    </FileSet>
                    <FileSet Name="constraint_1" Type="ConstrainFiles">
                    </FileSet>
                </FileSets>
                <TOP_MODULE>
                    <LABEL></LABEL>
                    <MODULE>{top}</MODULE>
                    <CREATEINDEX>user</CREATEINDEX>
                </TOP_MODULE>
                <Property>
                </Property>
                <Device_Settings>
                </Device_Settings>
                <Configurations>
                </Configurations>
            </Project>

            """;
    }

    private static string Entry(string path, int order, string set) => $$"""
                <File Path="{{path}}">
                    <FileInfo>
                        <Attr Name="UsedInSyn" Val="true"/>
                        <Attr Name="UsedInP&R" Val="true"/>
                        <Attr Name="BelongTo" Val="{{set}}"/>
                        <Attr Name="CompileOrder" Val="{{order}}"/>
                    </FileInfo>
                </File>

    """;

    private static void Step(StringBuilder sb, string name, string command) =>
        sb.Append("zc_step ").Append(name).Append(' ').Append(command).Append('\n');

    /// <summary>8 是 TD 的默认速度，不写；其它值显式写出来。</summary>
    private static string SpeedArg(int speed) =>
        speed is >= 1 and <= 9 && speed != 8 ? $" -spd {speed}" : "";

    /// <summary>会拼进 Tcl 的词，只允许字母数字和下划线，防止把脚本语法弄坏。</summary>
    private static void CheckToken(string token)
    {
        if (!Regex.IsMatch(token, @"^[A-Za-z0-9_.\-]+$"))
            throw new InvalidOperationException($"「{token}」含有不能写进 TD 脚本的字符。");
    }
}
