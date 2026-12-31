using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace HanLin.ToDo;

// Commands, selection and the block model must agree on the part of a line
// occupied by a Markdown prefix. Do not consume whitespace from the next line.
internal static class MarkdownEditorCore
{
    internal static readonly Regex Prefix = new(
        @"^(?<indent>[ \t]*)(?<marker>#{1,6}(?= )|>|(?<list>[-*+]|(?<number>[0-9]{1,9})[.)]))[ \t]+(?(list)(?:(?<task>\[[ xX]\])[ \t]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string NextListPrefix(Match match)
    {
        string marker = match.Groups["marker"].Value;
        if (int.TryParse(match.Groups["number"].Value, out int number))
            marker = (number + 1).ToString(CultureInfo.InvariantCulture) + marker[^1];
        return match.Groups["indent"].Value + marker + (match.Groups["task"].Success ? " [ ] " : " ");
    }

    internal const string Table = "| 列一 | 列二 |\n| --- | --- |\n|  |  |\n";
    internal const string Fence = "```\n\n```\n";
    internal static string Shortcut(string prefix) => prefix switch
    {
        "" => "Ctrl+Alt+0",
        ['#', ..] => "Ctrl+Alt+" + (prefix.Length - 1),
        "- " => "Ctrl+Shift+8",
        "1. " => "Ctrl+Shift+7",
        "- [ ] " => "Ctrl+L",
        "> " => "Ctrl+Shift+9",
        Fence => "Ctrl+Shift+K",
        Table => "Ctrl+O",
        _ => ""
    };

    internal static readonly (string Name, string Text)[] Styles =
    [
        ("正文", ""), ("一级标题", "# "), ("二级标题", "## "), ("三级标题", "### "),
        ("四级标题", "#### "), ("五级标题", "##### "), ("六级标题", "###### "),
        ("无序列表", "- "), ("有序列表", "1. "), ("待办复选框", "- [ ] "), ("引用段落", "> "),
        ("分割线", "---\n"), ("代码块", Fence), ("表格", Table)
    ];
}
