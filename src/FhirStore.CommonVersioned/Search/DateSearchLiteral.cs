// <copyright file="DateSearchLiteral.cs" company="Microsoft Corporation">
//     Copyright (c) Microsoft Corporation. All rights reserved.
//     Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// </copyright>

namespace FhirCandle.Search;

/// <summary>Parses a decoded date search literal into its precision interval in UTC.</summary>
internal static class DateSearchLiteral
{
    internal static bool TryParse(string? literal, out DateSearchRange range, out TimeSpan approxDelta)
    {
        range = default;
        approxDelta = TimeSpan.Zero;
        ReadOnlySpan<char> text = literal.AsSpan();
        if (text.Length < 4 || !TryReadNumber(text[..4], out int year) || year == 0)
        {
            return false;
        }

        int month = 1;
        if (text.Length > 4 &&
            (text.Length < 7 || text[4] != '-' || !TryReadNumber(text[5..7], out month) || month is < 1 or > 12))
        {
            return false;
        }

        int day = 1;
        int monthDays = DateTime.DaysInMonth(year, month);
        if (text.Length > 7 &&
            (text.Length < 10 || text[7] != '-' || !TryReadNumber(text[8..10], out day) || day < 1 || day > monthDays))
        {
            return false;
        }

        long timeTicks = 0;
        long offsetTicks = 0;
        (long width, int approxDays) = text.Length switch
        {
            4 => ((DateTime.IsLeapYear(year) ? 366 : 365) * TimeSpan.TicksPerDay, 365),
            // The longest two-month span is 62 days; 65 leaves a margin for time zones and inclusive endpoints.
            // Use the same fixed ap delta on both sides before saturation; AddMonths(2) would vary with
            // month length and make the window asymmetric around February.
            7 => (monthDays * TimeSpan.TicksPerDay, 65),
            10 => (TimeSpan.TicksPerDay, 31),
            _ => (0L, 1),
        };

        if (text.Length > 10 && !TryParseTime(text, out timeTicks, out width, out offsetTicks))
        {
            return false;
        }

        // Keep a fractional carry in ticks so an explicit offset can bring it back into range.
        long utcStart = new DateTime(year, month, day).Ticks + timeTicks - offsetTicks;
        if (!DateSearchRange.TryIntersect(utcStart, utcStart + width, out range))
        {
            return false;
        }

        approxDelta = TimeSpan.FromDays(approxDays);
        return true;
    }

    private static bool TryParseTime(ReadOnlySpan<char> text, out long ticks, out long width, out long offsetTicks)
    {
        ticks = 0;
        width = 0;
        offsetTicks = 0;
        if (text.Length < 16 || text[10] is not ('T' or 't') || text[13] != ':' ||
            !TryReadNumber(text[11..13], out int hour) || hour > 23 ||
            !TryReadNumber(text[14..16], out int minute) || minute > 59)
        {
            return false;
        }

        ticks = (hour * TimeSpan.TicksPerHour) + (minute * TimeSpan.TicksPerMinute);
        ReadOnlySpan<char> suffix = text[16..];
        if (suffix.IsEmpty)
        {
            width = TimeSpan.TicksPerMinute;
            return true;
        }

        // Preserve the effective ISO forms of the original length gate. In particular,
        // accepted offset minutes use the same one-second width as seconds literals.
        // Fractions at or beyond tick precision (7+ digits, e.g. the .NET round-trip form
        // "ss.fffffff+00:00", or more than 9 digits) bypass the length gate; their offset is
        // still validated by TryParseOffset and their width clamps to one tick below.
        if (!HasTickPrecisionFraction(text) &&
            text.Length is not (19 or 20 or 22 or 23 or 24 or 25 or 27 or 28 or 29 or 30))
        {
            return false;
        }

        if (suffix[0] == ':')
        {
            if (suffix.Length < 3 || !TryReadNumber(suffix[1..3], out int second) || second > 59)
            {
                return false;
            }

            ticks += second * TimeSpan.TicksPerSecond;
            width = TimeSpan.TicksPerSecond;
            suffix = suffix[3..];
            if (!suffix.IsEmpty && suffix[0] is '.' or ',')
            {
                // Use exact integer ticks, truncating digits beyond tick resolution so a
                // value never leaves the second (or year) it names, e.g. "...59.99999999Z".
                int i = 1;
                long fractionTicks = 0;
                long place = TimeSpan.TicksPerSecond / 10;
                while (i < suffix.Length && char.IsAsciiDigit(suffix[i]))
                {
                    fractionTicks += (suffix[i] - '0') * place;
                    place /= 10;

                    // The implicit range of a fraction with n digits is 10^-n seconds wide,
                    // clamped at the one-tick resolution of DateTimeOffset (7+ digits).
                    if (width > 1)
                    {
                        width /= 10;
                    }

                    i++;
                }

                if (i == 1)
                {
                    return false;
                }

                ticks += fractionTicks;
                suffix = suffix[i..];
            }
        }

        else
        {
            // Offset forms without seconds keep the legacy one-second width.
            width = TimeSpan.TicksPerSecond;
        }

        return TryParseOffset(suffix, out offsetTicks);
    }

    /// <summary>Determines whether a time literal has a seconds fraction of seven or more digits.</summary>
    private static bool HasTickPrecisionFraction(ReadOnlySpan<char> text)
    {
        if (text.Length <= 20 || text[16] != ':' || text[19] is not ('.' or ','))
        {
            return false;
        }

        int digits = 0;
        while (20 + digits < text.Length && char.IsAsciiDigit(text[20 + digits]))
        {
            digits++;
        }

        return digits >= 7;
    }

    private static bool TryParseOffset(ReadOnlySpan<char> text, out long ticks)
    {
        ticks = 0;
        if (text.IsEmpty || (text.Length == 1 && text[0] is 'Z' or 'z'))
        {
            return true;
        }

        char sign = text[0];
        if (sign is not ('+' or '-'))
        {
            return false;
        }

        ReadOnlySpan<char> zone = text[1..];
        int separator = zone.IndexOf(':');
        ReadOnlySpan<char> hours = separator >= 0 ? zone[..separator] : zone.Length > 2 ? zone[..^2] : zone;
        ReadOnlySpan<char> minutes = separator >= 0 ? zone[(separator + 1)..] : zone.Length > 2 ? zone[^2..] : default;
        int minute = 0;
        if (hours.Length is < 1 or > 2 || !TryReadNumber(hours, out int hour) || hour > 14 ||
            ((separator >= 0 || !minutes.IsEmpty) && (minutes.Length > 2 || !TryReadNumber(minutes, out minute) || minute > 59)) ||
            (hour == 14 && minute != 0))
        {
            return false;
        }

        ticks = ((hour * TimeSpan.TicksPerHour) + (minute * TimeSpan.TicksPerMinute)) * (sign == '-' ? -1 : 1);
        return true;
    }

    private static bool TryReadNumber(ReadOnlySpan<char> digits, out int value)
    {
        value = 0;
        foreach (char digit in digits)
        {
            if (!char.IsAsciiDigit(digit))
            {
                return false;
            }

            value = (value * 10) + (digit - '0');
        }

        return !digits.IsEmpty;
    }
}
