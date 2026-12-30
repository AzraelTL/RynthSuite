using RynthCore.Plugin.RynthNav;

namespace RynthNav.RouteTests;

// 12-28 20:31, leaving for a world event: the recall asked for the first wand in the pack, the
// server answered "skill too low" (0x0468) every time, and it asked again until 15 s ran out.
internal static partial class Program
{
    private static readonly uint[] TwoWands = [0x80000001, 0x80000002];

    private static void RunWandChoice()
    {
        Run(nameof(WandRefusedTriesTheNext), WandRefusedTriesTheNext);
        Run(nameof(WandTooBusyIsNotARefusal), WandTooBusyIsNotARefusal);
        Run(nameof(WandNeverArrivingIsDropped), WandNeverArrivingIsDropped);
        Run(nameof(WandLeftOutComesBack), WandLeftOutComesBack);
    }

    private static void WandRefusedTriesTheNext()
    {
        var w = new WandChoice();
        Check(w.Pick(TwoWands, 0) == TwoWands[0], "the first wand is asked first");
        w.Asked(TwoWands[0], errorSeq: 10);
        Check(w.Judge(10, 0x0468, TwoWands[0], 1500) == 0, "an old error says nothing about this wield");
        w.Asked(TwoWands[0], errorSeq: 10);
        Check(w.Judge(11, 0x0468, TwoWands[0], 3000) == TwoWands[0], "refused: that wand is given up on");
        Check(w.Pick(TwoWands, 3000) == TwoWands[1], "the next wand is asked");
        w.Asked(TwoWands[1], errorSeq: 11);
        Check(w.Judge(12, 0x0468, TwoWands[1], 4500) == TwoWands[1], "refused as well");
        Check(w.Pick(TwoWands, 4500) == 0, "none left");
    }

    private static void WandTooBusyIsNotARefusal()
    {
        var w = new WandChoice();
        w.Asked(TwoWands[0], 1);
        Check(w.Judge(2, 0x1D, TwoWands[0], 1500) == 0, "too busy: ask again");
        w.Asked(TwoWands[0], 2);
        Check(w.Judge(3, 0x0468, 0x80000009, 3000) == 0, "another item's refusal is not this wand's");
        Check(w.Pick(TwoWands, 3000) == TwoWands[0], "still the first wand");
    }

    private static void WandNeverArrivingIsDropped()
    {
        var w = new WandChoice();
        for (int i = 1; i < WandChoice.MaxTries; i++)
        {
            w.Asked(TwoWands[0], 0);
            Check(w.Judge(0, 0, 0, i * 1500) == 0, "not yet given up");
        }
        w.Asked(TwoWands[0], 0);
        Check(w.Judge(0, 0, 0, 4500) == TwoWands[0], "asked MaxTries times with no answer: next one");
        Check(w.Pick(TwoWands, 4500) == TwoWands[1], "the next wand");
    }

    private static void WandLeftOutComesBack()
    {
        var w = new WandChoice();
        w.Asked(TwoWands[0], 1);
        w.Judge(2, 0x0468, TwoWands[0], 1000);
        w.Reset();
        Check(w.Pick(TwoWands, 1000 + WandChoice.SkipMs - 1) == TwoWands[1], "the next recall leaves it out too");
        Check(w.Pick(TwoWands, 1000 + WandChoice.SkipMs) == TwoWands[0], "and tries it again later (rebuffed by then)");
    }
}
