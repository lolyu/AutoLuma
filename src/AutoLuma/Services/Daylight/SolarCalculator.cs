namespace AutoLuma.Services.Daylight;

public readonly record struct SolarPosition(
    double ElevationDegrees,
    double HourAngleDegrees,
    double DeclinationDegrees);

/// <summary>
/// NOAA solar position calculator supporting both hemispheres and offline operation.
/// </summary>
public static class SolarCalculator
{
    public static SolarPosition Calculate(double latitudeDeg, double longitudeDeg, DateTimeOffset timestamp)
    {
        double lat = Math.Clamp(latitudeDeg, -89.9, 89.9);
        double lon = Math.Clamp(longitudeDeg, -180.0, 180.0);
        DateTimeOffset utc = timestamp.ToUniversalTime();

        double julianDay = (utc.ToUnixTimeMilliseconds() / 86_400_000.0) + 2440587.5;
        double jc = (julianDay - 2451545.0) / 36525.0;

        double geomMeanLongSun = NormalizeDegrees(280.46646 + jc * (36000.76983 + jc * 0.0003032));
        double geomMeanAnomSun = 357.52911 + jc * (35999.05029 - 0.0001537 * jc);
        double eccentEarthOrbit = 0.016708634 - jc * (0.000042037 + 0.0000001267 * jc);

        double mRad = DegToRad(geomMeanAnomSun);
        double sunEqOfCtr =
            Math.Sin(mRad) * (1.914602 - jc * (0.004817 + 0.000014 * jc)) +
            Math.Sin(2.0 * mRad) * (0.019993 - 0.000101 * jc) +
            Math.Sin(3.0 * mRad) * 0.000289;

        double sunTrueLong = geomMeanLongSun + sunEqOfCtr;
        double omega = 125.04 - 1934.136 * jc;
        double sunAppLong = sunTrueLong - 0.00569 - 0.00478 * Math.Sin(DegToRad(omega));

        double meanObliqEcliptic = 23.0 + (26.0 + (21.448 - jc * (46.815 + jc * (0.00059 - jc * 0.001813))) / 60.0) / 60.0;
        double obliqCorr = meanObliqEcliptic + 0.00256 * Math.Cos(DegToRad(omega));

        double sinDecl = Math.Sin(DegToRad(obliqCorr)) * Math.Sin(DegToRad(sunAppLong));
        double declRad = Math.Asin(Math.Clamp(sinDecl, -1.0, 1.0));

        double tanHalfObliq = Math.Tan(DegToRad(obliqCorr / 2.0));
        double varY = tanHalfObliq * tanHalfObliq;
        double lRad = DegToRad(geomMeanLongSun);

        double eqOfTime = 4.0 * RadToDeg(
            varY * Math.Sin(2.0 * lRad)
            - 2.0 * eccentEarthOrbit * Math.Sin(mRad)
            + 4.0 * eccentEarthOrbit * varY * Math.Sin(mRad) * Math.Cos(2.0 * lRad)
            - 0.5 * varY * varY * Math.Sin(4.0 * lRad)
            - 1.25 * eccentEarthOrbit * eccentEarthOrbit * Math.Sin(2.0 * mRad));

        double utcMinutes = utc.TimeOfDay.TotalMinutes;
        double trueSolarTime = ((utcMinutes + eqOfTime + 4.0 * lon) % 1440.0 + 1440.0) % 1440.0;
        double hourAngleDeg = (trueSolarTime / 4.0) - 180.0;

        double latRad = DegToRad(lat);
        double haRad = DegToRad(hourAngleDeg);
        double cosZenith = Math.Clamp(
            Math.Sin(latRad) * Math.Sin(declRad) + Math.Cos(latRad) * Math.Cos(declRad) * Math.Cos(haRad),
            -1.0,
            1.0);

        double zenithDeg = RadToDeg(Math.Acos(cosZenith));
        double rawElevation = 90.0 - zenithDeg;
        double refraction = CalculateAtmosphericRefraction(rawElevation);

        return new SolarPosition(
            ElevationDegrees: rawElevation + refraction,
            HourAngleDegrees: hourAngleDeg,
            DeclinationDegrees: RadToDeg(declRad));
    }

    private static double CalculateAtmosphericRefraction(double elevationDeg)
    {
        if (elevationDeg > 85.0)
        {
            return 0.0;
        }

        double te = Math.Tan(DegToRad(elevationDeg));
        double arcSeconds;
        if (elevationDeg > 5.0)
        {
            arcSeconds = 58.1 / te - 0.07 / (te * te * te) + 0.000086 / Math.Pow(te, 5);
        }
        else if (elevationDeg > -0.575)
        {
            arcSeconds = 1735.0 + elevationDeg * (-518.2 + elevationDeg * (103.4 + elevationDeg * (-12.79 + elevationDeg * 0.711)));
        }
        else
        {
            arcSeconds = -20.774 / te;
        }

        return arcSeconds / 3600.0;
    }

    private static double NormalizeDegrees(double deg) => ((deg % 360.0) + 360.0) % 360.0;
    private static double DegToRad(double deg) => deg * (Math.PI / 180.0);
    private static double RadToDeg(double rad) => rad * (180.0 / Math.PI);
}
