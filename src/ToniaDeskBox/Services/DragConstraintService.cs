namespace ToniaDeskBox.Services;

/// <summary>
/// 盒子的几何约束求解（纯几何、不依赖 WPF，可直接单测）。
///
/// 拖动约束的硬规则只有两条：
/// 1. 盒子卡片必须完整留在工作区内；
/// 2. 与其它盒子的卡片之间至少保持 <c>gap</c> 的缝隙（不允许重叠，也不允许贴成一张）。
///
/// 旧的 SnapService 先推出重叠、最后再 Clamp 回工作区，边界附近会出现
/// "推出屏幕 → 被夹回来 → 又压在邻盒上" 的二次重叠；这里把边界钳制放进每一步候选
/// 内部，解出来的位置要么合法，要么退回上一有效位置，保证任意一帧都不重叠。
/// </summary>
public static class DragConstraintService
{
    /// <summary>
    /// 计算拖动中的合法落点。
    /// 输入 <paramref name="prevX"/>/<paramref name="prevY"/> 是上一有效位置（碰撞求解的锚点），
    /// 所有候选都会先夹进工作区再判碰撞，因此结果不会出现"越界"或"二次重叠"。
    /// </summary>
    public static (double X, double Y) ResolveDrag(
        double desiredX, double desiredY,
        double prevX, double prevY,
        double w, double h,
        BoxArea workArea,
        IReadOnlyList<BoxArea> obstacles,
        double gap)
    {
        // 1) 边界钳制先行：候选点已经合法地留在工作区内
        var cand = Clamp(desiredX, desiredY, w, h, workArea);
        if (!Collides(cand.X, cand.Y, w, h, obstacles, gap))
            return cand;

        // 2) 单轴滑动：贴着邻盒边缘横/竖滑走，不硬穿；
        //    与上一位置相同的候选不算滑动，否则会阻止下一步"贴到边上"。
        var sx = Clamp(desiredX, prevY, w, h, workArea);
        var sy = Clamp(prevX, desiredY, w, h, workArea);
        bool okX = !Near(sx.X, prevX) && !Collides(sx.X, sx.Y, w, h, obstacles, gap);
        bool okY = !Near(sy.Y, prevY) && !Collides(sy.X, sy.Y, w, h, obstacles, gap);
        if (okX || okY)
        {
            bool useX = okX && (!okY || Dist2(sx.X, sx.Y, desiredX, desiredY) <= Dist2(sy.X, sy.Y, desiredX, desiredY));
            return useX ? sx : sy;
        }

        // 3) 沿进入方向贴边推回：以 prev 相对障碍的方位决定推回哪一侧，
        //    不会因为指针越过盒子中点就"翻"到障碍另一侧。
        foreach (var o in obstacles)
        {
            if (BoxArea.OverlapArea(new BoxArea(cand.X, cand.Y, w, h), o, gap) <= 0) continue;

            (double X, double Y)? best = null;
            double bestDist = double.MaxValue;
            void Try(double x, double y)
            {
                var q = Clamp(x, y, w, h, workArea);
                if (Collides(q.X, q.Y, w, h, obstacles, gap)) return;
                double d = Dist2(q.X, q.Y, cand.X, cand.Y);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = q;
                }
            }

            const double tol = 0.5;
            if (prevX + w <= o.X - gap + tol) Try(o.X - gap - w, cand.Y);   // 从左侧靠近
            if (prevX >= o.Right + gap - tol) Try(o.Right + gap, cand.Y);    // 从右侧靠近
            if (prevY + h <= o.Y - gap + tol) Try(cand.X, o.Y - gap - h);    // 从上方靠近
            if (prevY >= o.Bottom + gap - tol) Try(cand.X, o.Bottom + gap);  // 从下方靠近

            if (best is { } b) return b;
        }

        // 4) 四周都被堵死（或上一位置已不合法）：退回上一有效位置，宁可不跟随也不能叠上去
        return Clamp(prevX, prevY, w, h, workArea);
    }

    /// <summary>卡片是否与任意障碍物相撞（按 gap 外扩，与落位 / 排版口径一致）。</summary>
    public static bool Collides(double x, double y, double w, double h,
        IReadOnlyList<BoxArea> obstacles, double gap)
    {
        var card = new BoxArea(x, y, w, h);
        for (int i = 0; i < obstacles.Count; i++)
            if (BoxArea.OverlapArea(card, obstacles[i], gap) > 0) return true;
        return false;
    }

    /// <summary>把卡片左上角夹进工作区；卡片比工作区还大时贴左上角，不产生非法区间。</summary>
    public static (double X, double Y) Clamp(double x, double y, double w, double h, BoxArea workArea)
    {
        double maxX = Math.Max(workArea.X, workArea.Right - w);
        double maxY = Math.Max(workArea.Y, workArea.Bottom - h);
        return (Math.Clamp(x, workArea.X, maxX), Math.Clamp(y, workArea.Y, maxY));
    }

    /// <summary>
    /// 调整大小期间的尺寸约束：盒子左上角固定、只向右/向下生长。
    /// 结果不会越过工作区右/下边界，也不会撞进其它盒子（保持 gap）。
    /// 起点本身合法时，返回的宽高不小于 minW/minH。
    /// </summary>
    public static (double W, double H) ConstrainResize(
        double left, double top,
        double desiredW, double desiredH,
        double minW, double minH,
        BoxArea workArea,
        IReadOnlyList<BoxArea> obstacles,
        double gap)
    {
        double maxWorkW = Math.Max(minW, workArea.Right - left);
        double maxWorkH = Math.Max(minH, workArea.Bottom - top);
        double w = Math.Clamp(desiredW, minW, maxWorkW);
        double h = Math.Clamp(desiredH, minH, maxWorkH);

        // 两轮：先按当前高度约束宽度，再按宽度约束高度；第二轮允许高度收缩后宽度回弹一点
        for (int pass = 0; pass < 2; pass++)
        {
            double limitW = maxWorkW;
            foreach (var o in obstacles)
            {
                if (o.Bottom + gap <= top + 0.5 || o.Y - gap >= top + h - 0.5) continue;
                double rightLimit = o.X - gap;
                if (rightLimit > left - 0.5) limitW = Math.Min(limitW, rightLimit - left);
            }
            w = Math.Clamp(desiredW, minW, Math.Max(minW, limitW));

            double limitH = maxWorkH;
            foreach (var o in obstacles)
            {
                if (o.Right + gap <= left + 0.5 || o.X - gap >= left + w - 0.5) continue;
                double bottomLimit = o.Y - gap;
                if (bottomLimit > top - 0.5) limitH = Math.Min(limitH, bottomLimit - top);
            }
            h = Math.Clamp(desiredH, minH, Math.Max(minH, limitH));
        }

        return (w, h);
    }

    /// <summary>
    /// 把一块已经与别人重叠的卡片（旧版本遗留的重叠布局 / 异常尺寸变化）就近挪到
    /// 不重叠的位置：每轮沿最小位移的可行方向推出当前撞上的障碍，循环内检测死循环。
    /// 找不到合法位置返回 false（调用方应保持原位，避免无意义地乱跳）。
    /// </summary>
    public static bool TrySeparate(
        double x, double y, double w, double h,
        BoxArea workArea, IReadOnlyList<BoxArea> obstacles, double gap,
        out double outX, out double outY)
    {
        var cur = Clamp(x, y, w, h, workArea);
        outX = cur.X;
        outY = cur.Y;
        var seen = new HashSet<(long, long)>();

        for (int iter = 0; iter < 16; iter++)
        {
            BoxArea? hit = null;
            for (int i = 0; i < obstacles.Count; i++)
            {
                if (BoxArea.OverlapArea(new BoxArea(cur.X, cur.Y, w, h), obstacles[i], gap) > 0)
                {
                    hit = obstacles[i];
                    break;
                }
            }
            if (hit is not { } o)
            {
                outX = cur.X;
                outY = cur.Y;
                return !Collides(cur.X, cur.Y, w, h, obstacles, gap);
            }

            if (!seen.Add(((long)Math.Round(cur.X * 4), (long)Math.Round(cur.Y * 4))))
                return false;

            (double X, double Y)? best = null;
            double bestDist = double.MaxValue;
            void Consider(double px, double py)
            {
                var q = Clamp(px, py, w, h, workArea);
                var qc = new BoxArea(q.X, q.Y, w, h);
                if (BoxArea.OverlapArea(qc, o, gap) > 0) return;   // 这一侧推不出去
                double d = Dist2(q.X, q.Y, cur.X, cur.Y);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = q;
                }
            }
            Consider(o.X - gap - w, cur.Y);
            Consider(o.Right + gap, cur.Y);
            Consider(cur.X, o.Y - gap - h);
            Consider(cur.X, o.Bottom + gap);

            if (best is { } b)
            {
                cur = b;
                continue;
            }

            // 单步推不出去：直接找一个全局空地作为兜底
            var (fx, fy) = BoxPlacementService.FindFreeSpot(workArea, w, h, obstacles, (cur.X, cur.Y));
            if (!Collides(fx, fy, w, h, obstacles, gap))
            {
                outX = fx;
                outY = fy;
                return true;
            }
            return false;
        }
        return false;
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) < 0.01;

    private static double Dist2(double x, double y, double ax, double ay)
    {
        double dx = x - ax, dy = y - ay;
        return dx * dx + dy * dy;
    }
}
