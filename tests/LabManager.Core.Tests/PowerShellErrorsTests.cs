using LabManager.Core.PowerShell;

namespace LabManager.Core.Tests;

public sealed class PowerShellErrorsTests
{
    /// <summary>What Windows PowerShell 5.1 wrote for an encoded command, with a line that a program wrote itself.</summary>
    private const string Output = "#< CLIXML\r\nAccess is denied.\r\n"
        + "<Objs Version=\"1.1.0.1\" xmlns=\"http://schemas.microsoft.com/powershell/2004/04\"><Obj S=\"progress\" RefId=\"0\"><MS><PR N=\"Record\"><AV>Preparing modules for first use.</AV></PR></MS></Obj>"
        + "<S S=\"warning\">a warning</S><S S=\"Error\">'&lt;x&gt;' is no name &amp; no path_x000D__x000A_</S><S S=\"Error\">    + CategoryInfo : NotSpecified_x000D__x000A_</S></Objs>";

    [Theory]
    [InlineData(Output)]
    [InlineData(Output + "\r\n<Objs Version=\"1.1.0.1\"><S S=\"Error\">not finis")] // the process was ended
    public void OnlyTheErrorsAreShown_WithoutTheXmlAroundThem(string output) =>
        Assert.Equal("Access is denied.\r\n'<x>' is no name & no path\r\n    + CategoryInfo : NotSpecified", PowerShellErrors.Read(output));

    [Fact]
    public void PlainText_StaysAsItIs() => Assert.Equal("The term '_x' & <y> is not recognized.", PowerShellErrors.Read("The term '_x' & <y> is not recognized.\r\n"));
}
