using Microsoft.Extensions.Localization;

namespace WebUIInfinite.Client.Pages.Components.Lm;

/// <summary>
/// Seat labels as shown in the game window title: <c>Client[PCB_%02d]</c> uses the
/// zero-based networkId, so PCB_00 is seat 1 (TERMINAL No. 1).
/// </summary>
public static class LmSeatLabel
{
    public static string Format(int seat) => $"Seat {seat} · PCB_{seat - 1:D2}";

    public static string Format(IStringLocalizer localizer, int seat)
        => string.Format(localizer["lmb_seat_label"], seat, seat - 1);
}
