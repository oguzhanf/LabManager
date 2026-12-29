using LabManager.Agent.Chat;

namespace LabManager.Agent.Tests;

public class AnswerTextTests
{
    private static string Show(AnswerPart part) =>
        $"{part.Kind}{(part.Marker.Length > 0 ? $" {part.Level} {part.Marker}" : "")}: " +
        string.Concat(part.Runs.Select(r => r.IsBold ? $"<b>{r.Text}</b>" : r.IsCode ? $"<c>{r.Text}</c>" : r.Text));

    private static List<string> Parse(string text) => AnswerText.Parse(text).Select(Show).ToList();

    [Fact]
    public void ParagraphsHeadingsListsAndStyles_AreTold_Apart()
    {
        var parts = Parse("## Labs\n**lab2** needs `Install remaining`.\nSecond line.\n\n- one\n  - nested\n2. two\n");

        Assert.Equal(
        [
            "Heading: Labs",
            "Paragraph: <b>lab2</b> needs <c>Install remaining</c>.\nSecond line.",
            "ListItem 0 •: one",
            "ListItem 1 •: nested",
            "ListItem 0 2.: two",
        ], parts);
    }

    [Fact]
    public void CodeAndTables_KeepTheirLines_AndTheirStars()
    {
        var parts = Parse("Run this:\n```powershell\nGet-VM **x**\n\n  Start-VM\n```\n| Name | State |\n|---|---|\nDone.");

        Assert.Equal(
        [
            "Paragraph: Run this:",
            "Code: <c>Get-VM **x**\n\n  Start-VM</c>",
            "Code: <c>| Name | State |\n|---|---|</c>",
            "Paragraph: Done.",
        ], parts);
    }

    [Fact]
    public void AHalfFinishedAnswer_IsShownAsFarAsItGoes()
    {
        Assert.Equal(["Paragraph: See **lab"], Parse("See **lab"));
        Assert.Equal(["Code: <c>Get-VM</c>"], Parse("```\nGet-VM"));
        Assert.Empty(Parse(""));
    }

    [Fact]
    public void ALink_ShowsWhereItGoes()
    {
        Assert.Equal(["Paragraph: [the docs](https://example.com/x)"], Parse("[the docs](https://example.com/x)"));
    }
}
