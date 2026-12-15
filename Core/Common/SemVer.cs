using System.Globalization;

#if UPDATER_SERVICE_STANDALONE
namespace UpdaterService;
#else
namespace Core.Common;
#endif

/// <summary>
/// Parser y comparador de SemVer 2.0.0 (con soporte opcional para versiones heredadas de 4 partes)
/// para validar manifiestos, evitar downgrades y verificar compatibilidad cliente/servidor.
/// </summary>
#if UPDATER_SERVICE_STANDALONE
internal readonly record struct SemVer : IComparable<SemVer>
#else
public readonly record struct SemVer : IComparable<SemVer>
#endif
{
    private SemVer(int major, int minor, int patch, int revision, string? preRelease, string? buildMetadata, string raw)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        PreRelease = preRelease;
        BuildMetadata = buildMetadata;
        Raw = raw;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public int Revision { get; }

    public string? PreRelease { get; }

    public string? BuildMetadata { get; }

    public string Raw { get; }

    public static bool TryParse(string? value, out SemVer result, bool allowFourPartVersion = false)
    {
        result = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value.IndexOfAny(['\r', '\n']) >= 0)
        {
            return false;
        }

        string? buildMetadata = null;
        string coreAndPre = value;
        int plusIndex = value.IndexOf('+');
        if (plusIndex >= 0)
        {
            buildMetadata = value[(plusIndex + 1)..];
            coreAndPre = value[..plusIndex];
            if (!IsValidDotSeparatedIdentifiers(buildMetadata, forbidLeadingZerosOnNumeric: false))
            {
                return false;
            }
        }

        string? preRelease = null;
        string core = coreAndPre;
        int dashIndex = coreAndPre.IndexOf('-');
        if (dashIndex >= 0)
        {
            preRelease = coreAndPre[(dashIndex + 1)..];
            core = coreAndPre[..dashIndex];
            if (!IsValidDotSeparatedIdentifiers(preRelease, forbidLeadingZerosOnNumeric: true))
            {
                return false;
            }
        }

        string[] coreParts = core.Split('.');
        bool isThreePart = coreParts.Length == 3;
        bool isFourPart = allowFourPartVersion && coreParts.Length == 4;
        if (!isThreePart && !isFourPart)
        {
            return false;
        }

        if (!TryParseCorePart(coreParts[0], out int major)
            || !TryParseCorePart(coreParts[1], out int minor)
            || !TryParseCorePart(coreParts[2], out int patch))
        {
            return false;
        }

        int revision = 0;
        if (isFourPart && !TryParseCorePart(coreParts[3], out revision))
        {
            return false;
        }

        result = new SemVer(major, minor, patch, revision, preRelease, buildMetadata, value);
        return true;
    }

    public int CompareTo(SemVer other)
    {
        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Revision.CompareTo(other.Revision);
        if (cmp != 0)
        {
            return cmp;
        }

        // SemVer 2.0.0 §10-11: los metadatos de build no afectan la precedencia y release > pre-release.
        bool thisHasPre = PreRelease is not null;
        bool otherHasPre = other.PreRelease is not null;
        if (!thisHasPre && !otherHasPre)
        {
            return 0;
        }

        if (!thisHasPre)
        {
            return 1;
        }

        if (!otherHasPre)
        {
            return -1;
        }

        string[] leftParts = PreRelease!.Split('.');
        string[] rightParts = other.PreRelease!.Split('.');
        int minLen = Math.Min(leftParts.Length, rightParts.Length);
        for (int i = 0; i < minLen; i++)
        {
            string left = leftParts[i];
            string right = rightParts[i];
            bool leftIsNumeric = IsAllAsciiDigits(left);
            bool rightIsNumeric = IsAllAsciiDigits(right);

            if (leftIsNumeric && rightIsNumeric)
            {
                int numCmp = CompareNumericIdentifiers(left, right);
                if (numCmp != 0)
                {
                    return numCmp;
                }
            }
            else if (leftIsNumeric != rightIsNumeric)
            {
                return leftIsNumeric ? -1 : 1;
            }
            else
            {
                int strCmp = string.CompareOrdinal(left, right);
                if (strCmp != 0)
                {
                    return strCmp;
                }
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    public static bool operator <(SemVer left, SemVer right) => left.CompareTo(right) < 0;

    public static bool operator <=(SemVer left, SemVer right) => left.CompareTo(right) <= 0;

    public static bool operator >(SemVer left, SemVer right) => left.CompareTo(right) > 0;

    public static bool operator >=(SemVer left, SemVer right) => left.CompareTo(right) >= 0;

    public override string ToString()
        => !string.IsNullOrEmpty(Raw) ? Raw : $"{Major}.{Minor}.{Patch}";

    private static bool TryParseCorePart(string segment, out int value)
    {
        value = 0;
        if (segment.Length == 0 || !IsAllAsciiDigits(segment))
        {
            return false;
        }

        if (segment.Length > 1 && segment[0] == '0')
        {
            return false;
        }

        return int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static bool IsValidDotSeparatedIdentifiers(string section, bool forbidLeadingZerosOnNumeric)
    {
        if (string.IsNullOrEmpty(section))
        {
            return false;
        }

        string[] segments = section.Split('.');
        foreach (string segment in segments)
        {
            if (segment.Length == 0)
            {
                return false;
            }

            foreach (char ch in segment)
            {
                if (!IsIdentifierChar(ch))
                {
                    return false;
                }
            }

            if (forbidLeadingZerosOnNumeric && IsAllAsciiDigits(segment) && segment.Length > 1 && segment[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIdentifierChar(char ch)
        => ch is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-';

    private static bool IsAllAsciiDigits(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static int CompareNumericIdentifiers(string left, string right)
    {
        string trimmedLeft = left.TrimStart('0');
        string trimmedRight = right.TrimStart('0');
        int lengthCmp = trimmedLeft.Length.CompareTo(trimmedRight.Length);
        return lengthCmp != 0 ? lengthCmp : string.CompareOrdinal(trimmedLeft, trimmedRight);
    }
}
