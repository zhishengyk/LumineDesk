using LumineDesk.Core.Protocol;
using LumineDesk.Platform.Windows.Input;

namespace LumineDesk.Platform.Windows.Tests.Input;

/// <summary>扫描码表与相对位移的 DPI 换算。不发送真实输入。</summary>
public class ScanCodeInputTests
{
    /// <summary>原生 720p 下菜单按窗口与 DPI 一次换算，隐藏指针后保持原视角速度。</summary>
    [Theory]
    [InlineData(96, 4, 6)]
    [InlineData(120, 5, 7)]
    [InlineData(144, 6, 9)]
    public void Native720pDistinguishesPointerFromCamera(int dpi, int pointer, int camera)
    {
        var visible = true;
        var moves = new List<(int X, int Y)>();
        var input = new ScanCodeInput(() => dpi, (x, y) =>
        {
            moves.Add((x, y));
            return true;
        }, () => visible);

        for (var i = 0; i < 6; i++)
        {
            Assert.True(input.MoveRelative(1, -1));
        }

        Assert.Equal(pointer, moves.Sum(move => move.X));
        Assert.Equal(-pointer, moves.Sum(move => move.Y));
        visible = false;
        Assert.True(input.MoveRelative(6, -6));
        Assert.Equal((camera, -camera), moves[^1]);
    }

    /// <summary>将模型输出按协议拆分后，两轴的总位移仍应等于按 BGI 比例换算的结果。</summary>
    [Theory]
    [InlineData(96, 100, -6)]
    [InlineData(120, 125, -7)]
    [InlineData(144, 150, -9)]
    [InlineData(168, 175, -10)]
    [InlineData(192, 200, -12)]
    public void RelativeMovesScaleAcrossAllSlices(int dpi, int expectedX, int expectedY)
    {
        var moves = new List<(int X, int Y)>();
        var input = new ScanCodeInput(() => dpi, (x, y) =>
        {
            moves.Add((x, y));
            return true;
        });
        var batch = ActionProtocol.Parse("<|action_start|>100 -6 0<|action_sep|>W<|action_end|>");
        foreach (var slice in batch.Actions)
        {
            Assert.True(input.MoveRelative(slice.Dx, slice.Dy));
        }

        Assert.Equal(ActionTiming.NumChunk, moves.Count);
        Assert.Equal(expectedX, moves.Sum(move => move.X));
        Assert.Equal(expectedY, moves.Sum(move => move.Y));
        Assert.Equal(100, batch.Actions.Sum(slice => slice.Dx));
        Assert.Equal(-6, batch.Actions.Sum(slice => slice.Dy));
    }

    /// <summary>小步反向移动能回到原点，换屏后按新比例重新累计，两个轴互不干扰。</summary>
    [Fact]
    public void RelativeMovesFollowMonitorChangesAndPreserveFractions()
    {
        var dpi = 144;
        var moves = new List<(int X, int Y)>();
        var input = new ScanCodeInput(() => dpi, (x, y) =>
        {
            moves.Add((x, y));
            return true;
        });

        input.MoveRelative(1, -1);
        input.MoveRelative(1, 0);
        input.MoveRelative(-2, 1);
        input.MoveRelative(1, -1);
        dpi = 168;
        input.MoveRelative(1, -1);
        input.MoveRelative(1, -1);
        dpi = 96;
        input.MoveRelative(-1, 1);

        Assert.Equal([(1, -1), (2, 0), (-3, 1), (1, -1), (1, -1), (2, -2), (-1, 1)], moves);
    }

    /// <summary>被系统拒绝的移动不计入后续切片的累计位移。</summary>
    [Fact]
    public void RejectedMoveDoesNotConsumeRemainder()
    {
        var attempts = new List<int>();
        var input = new ScanCodeInput(() => 144, (x, _) =>
        {
            attempts.Add(x);
            return attempts.Count != 2;
        });

        Assert.True(input.MoveRelative(1, 0));
        Assert.False(input.MoveRelative(1, 0));
        Assert.True(input.MoveRelative(1, 0));
        Assert.Equal([1, 2, 2], attempts);
    }

    /// <summary>协议中的每个规范按键名都能发送（否则模型输出的按键会在运行时报错）。</summary>
    [Fact]
    public void EveryProtocolKeyIsMapped()
    {
        var missing = KeyNames.CanonicalNames.Where(key => !ScanCodeInput.IsKnown(key)).ToList();
        Assert.Empty(missing);
    }

    /// <summary>未知按键名不认识，大小写不敏感。</summary>
    [Fact]
    public void UnknownKeysAreRejected()
    {
        Assert.False(ScanCodeInput.IsKnown("foo"));
        Assert.True(ScanCodeInput.IsKnown("W"));
        Assert.False(ScanCodeInput.IsKnown("lmb"));
        Assert.False(new ScanCodeInput().SetKey("foo", true));
    }
}
