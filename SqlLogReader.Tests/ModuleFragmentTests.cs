using SqlLogReader.Core.Models;
using Xunit;

namespace SqlLogReader.Tests;

public class ModuleFragmentTests
{
    [Fact]
    public void TwoLevelsRequireAllChildrenAndRebaseTheirOffsets()
    {
        var root = Convert.FromHexString(
            "30001100017C7FC92B01000000000000000600C00200200038803801020000000400020001000000FE040000D03E0000BF02000001000000");
        var parent = new LogRecord("1", "tx", "LOP_INSERT_ROWS", "LCX_TEXT_TREE", null, "0001:000002bf", "0", null)
        {
            Catalog = "sysobjvalues",
            Image = Convert.FromHexString("080034000000FE04000000000200F50102000100" +
                "681F000000000000BA02000001000000D03E000000000000BB02000001000000")
        };
        var tree = new ModuleFragments();
        tree.Observe(parent);
        var child = parent with
        {
            PageId = "0001:000002ba",
            Image = Convert.FromHexString("080024000000FE04000000000200F50101000000681F0000000000001003000001000000")
        };
        tree.Observe(child);
        Assert.Empty(tree.Pointers(root, "tx"));
        tree.Observe(child with { PageId = "0001:000002bb" });
        Assert.Empty(tree.Pointers(root, "tx")); // Duplicate leaf.
        tree.Observe(child with
        {
            PageId = "0001:000002bb",
            Image = Convert.FromHexString("080024000000FE04000000000200F50101000000681F0000000000001103000001000000")
        });
        Assert.Equal(new long[] { 8040, 16080 }, tree.Pointers(root, "tx").Select(p => p.End));
    }

    [Fact]
    public void DirectRootCanHaveHighFlagByte()
    {
        var root = Convert.FromHexString(
            "30001100011E76666101000000000000000600C0020020004480380102000000040000FF0100000029000000681F0000BA02000001000000382D0000BB02000001000000");
        Assert.Equal(new long[] { 8040, 11576 }, new ModuleFragments().Pointers(root, "tx").Select(p => p.End));
    }

    [Fact]
    public void TreeRequiresMatchingTransactionAndCompletePointerUpdates()
    {
        var root = Convert.FromHexString(
            "30001100017C7FC92B01000000000000000600C00200200038803801020000000400010001000000FE04000000C80000BF02000001000000");
        var insert = new LogRecord("1", "tx", "LOP_INSERT_ROWS", "LCX_TEXT_TREE", null, "0001:000002bf", "0", null)
        {
            Catalog = "sysobjvalues",
            Image = Convert.FromHexString("080064000000FE04000000000200F50105000000" +
                "681F000000000000BA02000001000000D03E000000000000BB02000001000000" +
                "385E000000000000BC02000001000000A07D000000000000BD02000001000000" +
                "089D000000000000BE02000001000000")
        };
        var update = insert with { Operation = "LOP_MODIFY_ROW", Image = null };
        var tree = new ModuleFragments();
        tree.Observe(insert);
        Assert.Empty(tree.Pointers(root, "tx"));
        tree.Observe(update with { Modification = new(16, 2, [5, 0], [6, 0]) });
        tree.Observe(update with { Modification = new(100, 0, [], Convert.FromHexString("70BC0000000000001003000001000000")) });
        tree.Observe(update with { Modification = new(16, 2, [6, 0], [7, 0]) });
        Assert.Empty(tree.Pointers(root, "tx"));
        tree.Observe(update with { Modification = new(116, 0, [], Convert.FromHexString("00C80000000000001103000001000000")) });
        Assert.Empty(tree.Pointers(root, "other"));
        Assert.Equal(new long[] { 8040, 16080, 24120, 32160, 40200, 48240, 51200 },
            tree.Pointers(root, "tx").Select(p => p.End));
        root[40]++;
        Assert.Empty(tree.Pointers(root, "tx"));
    }
}
