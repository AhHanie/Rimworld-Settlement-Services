using System;
using UnityEngine;
using Verse;
using Settlement_Services.Framework.Compat.Pirates;

namespace Settlement_Services.Services.Warcasket
{
    internal readonly record struct WarcasketColors(Color Shell, Color Helmet, Color Shoulders)
    {
        internal static WarcasketColors DefaultFor(Pawn pawn)
        {
            Color color = pawn.story.favoriteColor?.color ?? Color.white;
            if (!IsOpaqueColor(color)) color = Color.white;
            return new WarcasketColors(color, color, color);
        }

        internal Color ForRole(WarcasketRole role) => role switch
        {
            WarcasketRole.Shell => Shell,
            WarcasketRole.Helmet => Helmet,
            WarcasketRole.Shoulders => Shoulders,
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };

        internal WarcasketColors WithColor(WarcasketRole role, Color color) => role switch
        {
            WarcasketRole.Shell => this with { Shell = color },
            WarcasketRole.Helmet => this with { Helmet = color },
            WarcasketRole.Shoulders => this with { Shoulders = color },
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };

        internal bool IsValid => IsOpaqueColor(Shell) && IsOpaqueColor(Helmet) && IsOpaqueColor(Shoulders);

        private static bool IsOpaqueColor(Color color) => color.r is >= 0f and <= 1f
            && color.g is >= 0f and <= 1f && color.b is >= 0f and <= 1f && color.a == 1f;
    }
}
