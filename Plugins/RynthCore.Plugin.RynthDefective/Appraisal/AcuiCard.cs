// ============================================================================
//  RynthDefective - Appraisal/AcuiCard.cs
//  Draws an ItemCard (ItemCard.cs) in the Appraisal window's body, in the look of
//  gvbz's ACUI hover card: warm dark ground, gold name, muted labels, green and
//  red ratings, section titles you can fold. The same window keeps its pop-out,
//  pin and refresh chips, its menu and its scrolling (AppraisalWindow.cs).
//
//  CREDIT: the look (colours, section layout, the hover-card design) is ACUI by
//  gvbz, MIT licence, (c) 2026 gvbz, https://github.com/gvbz/ACUI . The window
//  says so in its footer and its menu, and THIRD-PARTY-NOTICES.md carries the
//  licence. Only the design's numbers are used here; no ACUI image or code is
//  copied (the art needs picture drawing, which a C# plugin can't do yet).
//
//  AC's render thread.
// ============================================================================

using System;
using System.Globalization;
using System.Numerics;
using ImGuiNET;
using RynthCore.Plugin.Shared;
using RynthCore.Plugin.Shared.RynthUi;
using RynthCore.PluginSdk;
using static RynthCore.Plugin.Shared.RynthUi.RynthUi;

namespace RynthCore.Plugin.RynthDefective.Appraisal;

internal sealed partial class AppraisalWindow
{
    /// <summary>What the footer and the menu say about the look.</summary>
    internal const string LookCredit = "Look: ACUI by gvbz (MIT)";
    internal const string LookCreditLong = "The card's look is ACUI by gvbz (MIT licence, github.com/gvbz/ACUI). Type: Quattrocento by Pablo Impallari (OFL), once the engine carries it.";

    /// <summary>The player folds or opens a section: the plugin saves the new mask. Render thread.</summary>
    public Action<int>? SetFolded { get; set; }
    private int _folded;

    // ACUI's colours (layouts/windows/hover_card, standards/tokens).
    private static readonly uint CardBg = Argb(0xFF16120E), CardBorder = Argb(0xFF907854), CardText = Argb(0xFFF9F9F3),
        CardMuted = Argb(0xFFA8A49A), CardGold = Argb(0xFFF6EAB3), CardGood = Argb(0xFF76CC70), CardBad = Argb(0xFFE26054),
        CardSpell = Argb(0xFF82B0FF), CardRule = Argb(0xFF544836), CellPlate = Argb(0xFF1E1913), CellEdge = Argb(0xFF3C3224),
        TagPlate = Argb(0xFF282118), ManaFill = Argb(0xFF5696EC), ManaTrack = Argb(0xFF221E1A), Hover = Argb(0x21FFECB4);

    // The eight damage types' squares: slashing, piercing, bludgeoning, cold, fire, acid, electric, nether.
    private static readonly uint[] TypeColor =
    {
        Argb(0xFFC9C5BA), Argb(0xFFD9B863), Argb(0xFFB08A5A), Argb(0xFF8FD3F0), Argb(0xFFE8803A), Argb(0xFF8FD35A), Argb(0xFFF2E25C), Argb(0xFFA070D8),
    };

    private uint Tone(CardTone t) => t switch
    {
        CardTone.Muted => CardMuted, CardTone.Gold => CardGold, CardTone.Good => CardGood, CardTone.Bad => CardBad, CardTone.Spell => CardSpell, _ => CardText,
    };

    /// <summary>The card's body in the child window; returns its height. Render thread.</summary>
    private float CardBody(ItemCard card, float width)
    {
        ImDrawListPtr dl = ImGui.GetWindowDrawList();
        Vector2 o = ImGui.GetCursorScreenPos();
        float pad = Px(Pad + 2), x = o.X + pad - Px(1), w = width - 2 * pad, y = o.Y + Px(2);
        ImFontPtr lf = Font(RynthUiFont.Ui10), sf = Font(RynthUiFont.Narrow9), bf = Font(RynthUiFont.UiBold14), tf = Font(RynthUiFont.UiBold11);
        float row = Fs(lf) + Px(5);

        foreach (CardSection s in card.Sections)
        {
            bool folded = s.Fold != CardFold.None && (_folded & (int)s.Fold) != 0;

            if (s.Title.Length > 0)
            {
                float th = Fs(tf) + Px(8);
                Vector2 p0 = new(x - Px(3), y), p1 = new(x + w + Px(3), y + th);
                if (s.Fold != CardFold.None)
                {
                    ImGui.SetCursorScreenPos(p0);
                    if (ImGui.InvisibleButton("##card_fold_" + (int)s.Fold, p1 - p0))
                    {
                        _folded ^= (int)s.Fold;
                        SetFolded?.Invoke(_folded);
                    }
                    if (ImGui.IsItemHovered()) dl.AddRectFilled(p0, p1, Hover, Px(2));
                    SafeImGui.SetItemTooltip(folded ? "Click to open this section (the choice is remembered)." : "Click to fold this section (the choice is remembered).");
                    Marker(dl, new Vector2(x + Px(4), y + th * 0.5f), folded, CardGold);
                }
                float tx = x + (s.Fold != CardFold.None ? Px(14) : 0);
                dl.AddText(tf, Fs(tf), new Vector2(MathF.Round(tx), MathF.Round(y + Px(4))), CardGold, s.Title);
                string right = folded ? s.Summary : s.Right;
                if (right.Length > 0)
                {
                    float tw = tf.CalcTextSizeA(Fs(tf), float.MaxValue, 0f, s.Title).X;
                    float room = x + w - (tx + tw + Px(10));
                    float rw = Math.Min(room, sf.CalcTextSizeA(Fs(sf), float.MaxValue, 0f, right).X);
                    Clip(dl, sf, Fs(sf), new Vector2(x + w - rw, y + Px(5)), folded ? Tone(s.SummaryTone) : CardMuted, right, room);
                }
                y += th;
                dl.AddLine(new Vector2(x, y), new Vector2(x + w, y), CardRule);
                y += Px(3);
                if (folded) { y += Px(3); continue; }
            }

            switch (s.Kind)
            {
                case CardKind.Figures:
                    foreach (CardRow r in s.Rows)
                    {
                        bool big = s.Title.Length == 0;
                        ImFontPtr vf = big ? bf : lf;
                        dl.AddText(lf, Fs(lf), new Vector2(x, MathF.Round(y + Px(2))), Tone(r.LabelTone), r.Label);
                        float vw = vf.CalcTextSizeA(Fs(vf), float.MaxValue, 0f, r.Value).X;
                        dl.AddText(vf, Fs(vf), new Vector2(MathF.Round(x + w - vw), MathF.Round(y + (big ? 0 : Px(2)))), Tone(r.ValueTone), r.Value);
                        y += big ? Fs(bf) + Px(4) : row;
                    }
                    break;

                case CardKind.Protection:
                    foreach (CardProtection p in s.Protection)
                    {
                        float sq = Px(9);
                        Vector2 q = new(x + Px(2), y + (row - sq) * 0.5f);
                        dl.AddRectFilled(q, q + new Vector2(sq, sq), TypeColor[Math.Clamp(p.Type, 0, TypeColor.Length - 1)], Px(2));
                        dl.AddRect(q, q + new Vector2(sq, sq), CellEdge, Px(2));
                        dl.AddText(lf, Fs(lf), new Vector2(MathF.Round(x + Px(16)), MathF.Round(y + Px(2))), CardText, p.Name + ":");
                        string num = p.Number.ToString("N0", CultureInfo.InvariantCulture);
                        float nw = lf.CalcTextSizeA(Fs(lf), float.MaxValue, 0f, num).X;
                        dl.AddText(lf, Fs(lf), new Vector2(MathF.Round(x + w - nw), MathF.Round(y + Px(2))), CardMuted, num);
                        float ww = lf.CalcTextSizeA(Fs(lf), float.MaxValue, 0f, p.Word).X;
                        dl.AddText(lf, Fs(lf), new Vector2(MathF.Round(x + w - nw - Px(6) - ww), MathF.Round(y + Px(2))), Tone(p.Tone), p.Word);
                        y += row;
                    }
                    break;

                case CardKind.Cells:
                {
                    int per = 4, n = s.Cells.Count;
                    float gap = Px(4), cw = (w - gap * (per - 1)) / per, ch = Fs(lf) + Fs(sf) + Px(9);
                    for (int i = 0; i < n; i++)
                    {
                        float cx = x + (i % per) * (cw + gap), cy = y + (i / per) * (ch + gap);
                        dl.AddRectFilled(new Vector2(cx, cy), new Vector2(cx + cw, cy + ch), CellPlate, Px(2));
                        dl.AddRect(new Vector2(cx, cy), new Vector2(cx + cw, cy + ch), CellEdge, Px(2));
                        CardCell c = s.Cells[i];
                        bool neg = c.Value.StartsWith('-');
                        float vw = lf.CalcTextSizeA(Fs(lf), float.MaxValue, 0f, c.Value).X;
                        dl.AddText(lf, Fs(lf), new Vector2(MathF.Round(cx + (cw - vw) * 0.5f), MathF.Round(cy + Px(3))), neg ? CardBad : CardText, c.Value);
                        float lw = Math.Min(cw - Px(2), sf.CalcTextSizeA(Fs(sf), float.MaxValue, 0f, c.Label).X);
                        Clip(dl, sf, Fs(sf), new Vector2(cx + (cw - lw) * 0.5f, cy + Px(4) + Fs(lf)), CardMuted, c.Label, cw - Px(2));
                    }
                    y += ((n + per - 1) / per) * (ch + gap);
                    break;
                }

                case CardKind.Tags:
                {
                    float tx = x, th = Fs(sf) + Px(6);
                    foreach (string tag in s.Tags)
                    {
                        float tw = sf.CalcTextSizeA(Fs(sf), float.MaxValue, 0f, tag).X + Px(10);
                        if (tx > x && tx + tw > x + w) { tx = x; y += th + Px(3); }
                        dl.AddRectFilled(new Vector2(tx, y), new Vector2(tx + tw, y + th), TagPlate, Px(2));
                        dl.AddRect(new Vector2(tx, y), new Vector2(tx + tw, y + th), CellEdge, Px(2));
                        dl.AddText(sf, Fs(sf), new Vector2(MathF.Round(tx + Px(5)), MathF.Round(y + Px(3))), CardText, tag);
                        tx += tw + Px(4);
                    }
                    y += th + Px(5);
                    break;
                }

                case CardKind.Spells:
                    foreach (CardSpell sp in s.Spells)
                    {
                        dl.AddText(lf, Fs(lf), new Vector2(x, MathF.Round(y + Px(2))), CardSpell, sp.Name);
                        if (sp.Note.Length > 0)
                        {
                            float nw = sf.CalcTextSizeA(Fs(sf), float.MaxValue, 0f, sp.Note).X;
                            dl.AddText(sf, Fs(sf), new Vector2(MathF.Round(x + w - nw), MathF.Round(y + Px(3))), CardMuted, sp.Note);
                        }
                        y += row;
                    }
                    if (s.ManaMax > 0)
                    {
                        float bh = Px(8);
                        dl.AddRectFilled(new Vector2(x, y + Px(2)), new Vector2(x + w, y + Px(2) + bh), ManaTrack, Px(2));
                        float f = Math.Clamp((float)s.ManaCur / s.ManaMax, 0f, 1f);
                        if (f > 0) dl.AddRectFilled(new Vector2(x, y + Px(2)), new Vector2(x + w * f, y + Px(2) + bh), ManaFill, Px(2));
                        dl.AddRect(new Vector2(x, y + Px(2)), new Vector2(x + w, y + Px(2) + bh), CellEdge, Px(2));
                        y += bh + Px(5);
                        string mana = s.ManaCur.ToString("N0", CultureInfo.InvariantCulture) + " / " + s.ManaMax.ToString("N0", CultureInfo.InvariantCulture) + " mana";
                        dl.AddText(sf, Fs(sf), new Vector2(x, MathF.Round(y)), CardMuted, mana);
                        if (s.ManaNote.Length > 0)
                        {
                            float nw = sf.CalcTextSizeA(Fs(sf), float.MaxValue, 0f, s.ManaNote).X;
                            dl.AddText(sf, Fs(sf), new Vector2(MathF.Round(x + w - nw), MathF.Round(y)), CardMuted, s.ManaNote);
                        }
                        y += Fs(sf) + Px(4);
                    }
                    break;

                case CardKind.Text:
                    y += Px(2);
                    foreach (string line in s.Text.Split('\n'))
                        y = Wrapped(dl, lf, new Vector2(x, y), w, line, CardMuted) + Px(2);
                    break;
            }
            y += Px(4);
        }

        // The foot: Value and Burden.
        dl.AddLine(new Vector2(x, y), new Vector2(x + w, y), CardRule);
        y += Px(4);
        dl.AddText(lf, Fs(lf), new Vector2(x, MathF.Round(y)), CardMuted, "Value");
        float vlw = lf.CalcTextSizeA(Fs(lf), float.MaxValue, 0f, card.Value).X;
        dl.AddText(lf, Fs(lf), new Vector2(MathF.Round(x + w * 0.5f - vlw - Px(8)), MathF.Round(y)), CardText, card.Value);
        dl.AddText(lf, Fs(lf), new Vector2(MathF.Round(x + w * 0.5f), MathF.Round(y)), CardMuted, "Burden");
        float blw = lf.CalcTextSizeA(Fs(lf), float.MaxValue, 0f, card.Burden).X;
        dl.AddText(lf, Fs(lf), new Vector2(MathF.Round(x + w - blw), MathF.Round(y)), CardText, card.Burden);
        y += Fs(lf) + Px(6);

        float h = y - o.Y;
        ImGui.SetCursorScreenPos(o);
        ImGui.Dummy(new Vector2(Math.Max(1, width), Math.Max(1, h)));
        return h;
    }

    /// <summary>The fold marker: a triangle pointing right (folded) or down (open).</summary>
    private void Marker(ImDrawListPtr dl, Vector2 c, bool folded, uint color)
    {
        float r = Px(3.5f);
        if (folded) dl.AddTriangleFilled(new Vector2(c.X - r * 0.6f, c.Y - r), new Vector2(c.X - r * 0.6f, c.Y + r), new Vector2(c.X + r, c.Y), color);
        else dl.AddTriangleFilled(new Vector2(c.X - r, c.Y - r * 0.6f), new Vector2(c.X + r, c.Y - r * 0.6f), new Vector2(c.X, c.Y + r), color);
    }
}
