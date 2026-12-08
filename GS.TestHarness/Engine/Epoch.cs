/* Copyright(C) 2026  Rob Morgan (robert.morgan.e@gmail.com)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published
    by the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using GS.TestHarness.Engine.Checks;

namespace GS.TestHarness.Engine;

/// <summary>
/// Precession between J2000 and the equinox of date (IAU 1976, as a rotation, so it holds at the pole too): enough to
/// tell which of the two epochs a reported position is in, since they differ by about 0.1 to 0.4 degrees today.
/// </summary>
public static class Epoch
{
    private static readonly DateTime J2000 = new(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>J2000 coordinates as the equinox of <paramref name="utc"/> (JNOW) has them.</summary>
    public static (double Ra, double Dec) ToDate(double raHours, double decDegrees, DateTime utc) => Rotate(raHours, decDegrees, utc, false);

    /// <summary>Coordinates of the equinox of <paramref name="utc"/> (JNOW) as J2000 has them.</summary>
    public static (double Ra, double Dec) ToJ2000(double raHours, double decDegrees, DateTime utc) => Rotate(raHours, decDegrees, utc, true);

    private static (double Ra, double Dec) Rotate(double raHours, double decDegrees, DateTime utc, bool inverse)
    {
        var t = (utc - J2000).TotalDays / 36525.0;
        const double arcsec = Math.PI / 180 / 3600;
        var zeta = (2306.2181 * t + 0.30188 * t * t) * arcsec;
        var z = (2306.2181 * t + 1.09468 * t * t) * arcsec;
        var theta = (2004.3109 * t - 0.42665 * t * t) * arcsec;
        double cz = Math.Cos(zeta), sz = Math.Sin(zeta), cZ = Math.Cos(z), sZ = Math.Sin(z), ct = Math.Cos(theta), st = Math.Sin(theta);
        // J2000 -> date.
        double[,] p =
        {
            { cz * ct * cZ - sz * sZ, -sz * ct * cZ - cz * sZ, -st * cZ },
            { cz * ct * sZ + sz * cZ, -sz * ct * sZ + cz * cZ, -st * sZ },
            { cz * st, -sz * st, ct }
        };
        var ra = raHours * Math.PI / 12;
        var dec = decDegrees * Math.PI / 180;
        double[] v = [Math.Cos(dec) * Math.Cos(ra), Math.Cos(dec) * Math.Sin(ra), Math.Sin(dec)];
        double[] r = new double[3];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
                r[i] += (inverse ? p[j, i] : p[i, j]) * v[j];
        var outRa = Values.Wrap24(Math.Atan2(r[1], r[0]) * 12 / Math.PI);
        var outDec = Math.Asin(Math.Clamp(r[2], -1, 1)) * 180 / Math.PI;
        return (outRa, outDec);
    }
}
