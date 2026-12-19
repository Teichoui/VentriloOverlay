namespace VentriloOverlay;

/// <summary>
/// Finds the small green "this person is talking" dots Ventrilo draws in the channel list.
/// </summary>
static class SpeakerScan
{
    public readonly record struct Dot(int X, int Y, int Width, int Height, bool Speaking);

    public static List<Dot> FindSpeakingDots(byte[] bgra, int width, int height, int stride, int scanWidth)
    {
        return SpeakingOnly(FindAllDots(bgra, width, height, stride, scanWidth), height);
    }

    static byte[] _visit = [];

    static byte[] VisitBuffer(int length)
    {
        if (_visit.Length < length) _visit = new byte[length];
        else Array.Clear(_visit, 0, length);
        return _visit;
    }

    /// <summary>
    /// Speaking dots for users in the same channel as the local user (the row with the You badge).
    /// FoundMe is false when that badge is scrolled off the list.
    /// </summary>
    public readonly record struct Roster(bool FoundMe, int MyY, Dot[] People, int ChannelTop, int ChannelBottom, bool Clipped);

    public static Roster ReadRoster(byte[] bgra, int width, int height, int stride, int scanWidth, int dpi = 96)
    {
        var dots = FindAllDots(bgra, width, height, stride, scanWidth);
        if (!TryFindMyRow(bgra, width, height, stride, scanWidth, dots, out int myY, out int myX))
            return new(false, 0, [], 0, 0, false);

        var column = dots.Where(d => Math.Abs(d.X - myX) <= 12).OrderBy(d => d.Y).ToList();
        int me = column.FindIndex(d => Math.Abs(d.Y - myY) <= 18);
        if (me < 0) return new(false, 0, [], 0, 0, false);

        int pitch = RowPitch(column);
        int limit = Math.Min((int)(pitch * 1.5), 42);
        int start = me;
        while (start > 0 && column[start].Y - column[start - 1].Y <= limit) start--;
        int end = me;
        while (end + 1 < column.Count && column[end + 1].Y - column[end].Y <= limit) end++;

        int listBottom = height - Math.Max(36, height / 14);
        int top = ListTop(bgra, width, height, stride, column[start].Y, dpi, pitch);
        bool clipped = column[start].Y < top || column[end].Y > listBottom - pitch;
        return new(true, column[me].Y, column.ToArray(), column[start].Y - 8, column[end].Y + 8, clipped);
    }

    public static bool TryCurrentChannelSpeakers(
        byte[] bgra, int width, int height, int stride, int scanWidth,
        out List<Dot> speakers)
    {
        var roster = ReadRoster(bgra, width, height, stride, scanWidth);
        if (!roster.FoundMe)
        {
            speakers = [];
            return false;
        }

        speakers = roster.People
            .Where(p => p.Speaking && p.Y >= roster.ChannelTop && p.Y <= roster.ChannelBottom)
            .ToList();
        return true;
    }

    public static List<Dot> FindAllDots(byte[] bgra, int width, int height, int stride, int scanWidth)
    {
        scanWidth = Math.Clamp(scanWidth, 1, width);
        int bottom = height - Math.Max(36, height / 14);
        var visited = VisitBuffer(width * height);
        var dots = new List<Dot>();
        for (int y = 0; y < bottom; y++)
        {
            int row = y * stride;
            for (int x = 0; x < scanWidth; x++)
            {
                int vi = y * width + x;
                if (visited[vi] != 0) continue;
                int i = row + x * 4;
                bool green = IsSpeakingGreen(bgra[i], bgra[i + 1], bgra[i + 2]);
                bool gray = !green && IsIdleGray(bgra[i], bgra[i + 1], bgra[i + 2]);
                if (!green && !gray) continue;
                if (TryBlob(bgra, width, height, stride, scanWidth, bottom, visited, x, y, green, out var dot))
                    dots.Add(dot);
            }
        }
        return dots;
    }

    static List<Dot> SpeakingOnly(List<Dot> dots, int height)
    {
        var green = dots.Where(d => d.Speaking).ToList();
        var gray = dots.Where(d => !d.Speaking).ToList();
        if (green.Count == 0) return green;

        if (gray.Count == 0)
        {
            int minY = (int)(height * 0.16);
            int maxY = height - Math.Max(36, height / 14);
            return green.Where(g => g.Y >= minY && g.Y <= maxY).ToList();
        }

        int row = RowPitch(gray);
        int top = gray.Min(g => g.Y) - row;
        int bottom = gray.Max(g => g.Y) + row;
        return green.Where(g => g.Y >= top && g.Y <= bottom).ToList();
    }

    static bool TryFindMyRow(byte[] bgra, int width, int height, int stride, int scanWidth, List<Dot> dots, out int rowY, out int rowX)
    {
        rowY = 0;
        rowX = 0;
        int bottom = height - Math.Max(36, height / 14);
        var visited = VisitBuffer(width * height);
        int bestY = -1;
        int bestX = -1;
        int bestWidth = 0;

        for (int y = 0; y < bottom; y++)
        {
            int row = y * stride;
            for (int x = 0; x < scanWidth; x++)
            {
                int vi = y * width + x;
                if (visited[vi] != 0) continue;
                int i = row + x * 4;
                if (!IsYouBlue(bgra[i], bgra[i + 1], bgra[i + 2])) continue;
                if (!TryBadge(bgra, width, stride, scanWidth, bottom, visited, x, y, out int cx, out int cy, out int badgeWidth))
                    continue;
                var dot = dots.FirstOrDefault(d => Math.Abs(d.Y - cy) <= 18 && cx > d.X + 20);
                if (dot.Width == 0) continue;
                if (badgeWidth > bestWidth)
                {
                    bestWidth = badgeWidth;
                    bestY = dot.Y;
                    bestX = dot.X;
                }
            }
        }

        if (bestY < 0) return false;
        rowY = bestY;
        rowX = bestX;
        return true;
    }

    static bool TryBadge(
        byte[] bgra, int width, int stride, int scanWidth, int bottom,
        byte[] visited, int startX, int startY, out int centerX, out int centerY, out int badgeWidth)
    {
        centerX = centerY = badgeWidth = 0;
        int minX = startX, maxX = startX, minY = startY, maxY = startY, area = 0;
        var stack = new Stack<(int X, int Y)>(64);
        stack.Push((startX, startY));
        visited[startY * width + startX] = 1;
        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            area++;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (area > 900 || maxX - minX > 80) return false;
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)bottom) continue;
                int row = ny * stride;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if ((uint)nx >= (uint)scanWidth) continue;
                    int vi = ny * width + nx;
                    if (visited[vi] != 0) continue;
                    int p = row + nx * 4;
                    if (!IsYouBlue(bgra[p], bgra[p + 1], bgra[p + 2])) continue;
                    visited[vi] = 1;
                    stack.Push((nx, ny));
                }
            }
        }

        badgeWidth = maxX - minX + 1;
        int badgeHeight = maxY - minY + 1;
        // Folder icons are the same blue, but they are small squares. The You badge is wider.
        if (badgeWidth < 22 || badgeHeight < 8 || badgeHeight > 24) return false;
        centerX = minX + badgeWidth / 2;
        centerY = minY + badgeHeight / 2;
        return true;
    }

    static bool IsYouBlue(byte b, byte g, byte r)
    {
        return b is >= 190 and <= 245 && g is >= 130 and <= 200 && r is >= 50 and <= 120 && b > g + 30 && g > r + 40;
    }

    static int ListTop(byte[] bgra, int width, int height, int stride, int nearY, int dpi, int pitch)
    {
        int y = Math.Clamp(nearY, 0, height - 1);
        for (int x = 2; x <= Math.Min(16, width - 1); x++)
        {
            if (!IsListPanel(bgra, stride, x, y)) continue;
            int panelTop = y;
            while (panelTop > 0 && IsListPanel(bgra, stride, x, panelTop - 1)) panelTop--;
            // A title row sits above the first member. Less room than that means the channel is cut off.
            if (panelTop > 0)
                return panelTop + pitch;
        }

        if (dpi <= 0) dpi = 96;
        return Math.Max(80, (int)Math.Round(110.0 * dpi / 96.0));
    }

    static bool IsListPanel(byte[] bgra, int stride, int x, int y)
    {
        int i = y * stride + x * 4;
        byte b = bgra[i], g = bgra[i + 1], r = bgra[i + 2];
        if (r <= 24 && g <= 26 && b <= 30) return true;
        return b is >= 60 and <= 80 && g is >= 44 and <= 58 && r is >= 24 and <= 40 && b > g + 10;
    }

    static int RowPitch(List<Dot> gray)
    {
        if (gray.Count < 2) return 31;
        var ys = gray.Select(g => g.Y).OrderBy(y => y).ToArray();
        var gaps = new List<int>();
        for (int i = 1; i < ys.Length; i++)
        {
            int gap = ys[i] - ys[i - 1];
            // Adjacent names sit about 31px apart. A wider gap is a channel break, not a row.
            if (gap >= 16 && gap <= 40) gaps.Add(gap);
        }
        if (gaps.Count < 2) return 31;
        gaps.Sort();
        return Math.Min(gaps[gaps.Count / 2], 36);
    }

    static bool TryBlob(
        byte[] bgra, int width, int height, int stride, int scanWidth, int bottom,
        byte[] visited, int startX, int startY, bool wantGreen, out Dot dot)
    {
        dot = default;
        int minX = startX, maxX = startX, minY = startY, maxY = startY, area = 0;
        var stack = new Stack<(int X, int Y)>(64);
        stack.Push((startX, startY));
        visited[startY * width + startX] = 1;

        while (stack.Count > 0)
        {
            var (x, y) = stack.Pop();
            area++;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (area > 180 || (maxX - minX) > 20 || (maxY - minY) > 20)
            {
                // Not a status dot. Flood the rest so we don't revisit it, then reject.
                Drain(bgra, width, height, stride, scanWidth, bottom, visited, stack, wantGreen);
                return false;
            }

            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if (ny < 0 || ny >= bottom) continue;
                int row = ny * stride;
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = x + dx;
                    if (nx < 0 || nx >= scanWidth) continue;
                    int vi = ny * width + nx;
                    if (visited[vi] != 0) continue;
                    int i = row + nx * 4;
                    bool match = wantGreen
                        ? IsSpeakingGreen(bgra[i], bgra[i + 1], bgra[i + 2])
                        : IsIdleGray(bgra[i], bgra[i + 1], bgra[i + 2]);
                    if (!match) continue;
                    visited[vi] = 1;
                    stack.Push((nx, ny));
                }
            }
        }

        int w = maxX - minX + 1;
        int h = maxY - minY + 1;
        if (w < 8 || h < 8 || w > 18 || h > 18) return false;
        float aspect = w / (float)h;
        if (aspect < 0.75f || aspect > 1.35f) return false;
        float fill = area / (float)(w * h);
        // A speaking dot is a filled circle. The green play icon beside a game is a triangle.
        if (fill < 0.68f) return false;
        dot = new Dot(minX + w / 2, minY + h / 2, w, h, wantGreen);
        return true;
    }

    static void Drain(
        byte[] bgra, int width, int height, int stride, int scanWidth, int bottom,
        byte[] visited, Stack<(int X, int Y)> stack, bool wantGreen)
    {
        int guard = 0;
        while (stack.Count > 0 && guard++ < 8000)
        {
            var (x, y) = stack.Pop();
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)bottom) continue;
                int row = ny * stride;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if ((uint)nx >= (uint)scanWidth) continue;
                    int vi = ny * width + nx;
                    if (visited[vi] != 0) continue;
                    int i = row + nx * 4;
                    bool match = wantGreen
                        ? IsSpeakingGreen(bgra[i], bgra[i + 1], bgra[i + 2])
                        : IsIdleGray(bgra[i], bgra[i + 1], bgra[i + 2]);
                    if (!match) continue;
                    visited[vi] = 1;
                    stack.Push((nx, ny));
                }
            }
        }
    }

    public static bool IsSpeakingGreen(byte b, byte g, byte r)
    {
        if (g < 150) return false;
        if (g < r + 50) return false;
        if (g < b + 30) return false;
        return true;
    }

    public static bool IsIdleGray(byte b, byte g, byte r)
    {
        int max = Math.Max(r, Math.Max(g, b));
        int min = Math.Min(r, Math.Min(g, b));
        if (max - min > 30) return false;
        return max is >= 45 and <= 120;
    }

    public static string SnapToKnown(string ocr, IReadOnlyList<string> names)
    {
        var trimmed = Clean(ocr);
        if (trimmed.Length == 0) return "";

        foreach (var name in names)
        {
            if (string.Equals(trimmed, name, StringComparison.OrdinalIgnoreCase))
                return name;
        }

        var token = trimmed.Split(' ', 2)[0].Trim('(', ')', ':', '.', ',', '-', '•', '|');
        if (token.Length == 0) return trimmed;

        string? best = null;
        int bestDist = 99;
        int second = 99;
        foreach (var name in names)
        {
            if (token.Length >= 3 &&
                trimmed.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                (trimmed.Length == name.Length || trimmed[name.Length] is ' ' or '('))
                return name;

            int dist = Distance(token.ToLowerInvariant(), name.ToLowerInvariant());
            if (name.StartsWith(token, StringComparison.OrdinalIgnoreCase) ||
                token.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            {
                int extra = Math.Abs(name.Length - token.Length);
                if (extra <= 2) dist = Math.Min(dist, extra == 0 ? 0 : 1);
            }

            if (dist < bestDist)
            {
                second = bestDist;
                bestDist = dist;
                best = name;
            }
            else if (dist < second)
            {
                second = dist;
            }
        }

        int limit = token.Length <= 4 ? 0 : 1;
        if (best != null && bestDist == 0) return best;
        if (best != null && bestDist <= limit && second > bestDist) return best;
        return trimmed;
    }

    public static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var chars = text.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        var collapsed = string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        collapsed = System.Text.RegularExpressions.Regex.Replace(collapsed, @"\s+\d+%$", "");
        return collapsed.Trim();
    }

    public static int Distance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }
}
