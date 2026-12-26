using Microsoft.UI.Input;
using OhMyHyperConnect.Core.Transfers;
using Windows.Graphics;

namespace OhMyHyperConnect.Devices;

internal sealed partial class ScreenWindow
{
    // 所有尺寸都是桌面物理像素。只有去掉左右边框、标题栏和底部工具栏后才是视频视口。
    private readonly record struct ScreenGeometry(RectInt32 Area, int Dpi, int FrameWidth, int ReservedHeight,
        double LockedAspect)
    {
        private double Scale => Dpi / 96.0;

        internal bool MatchesOrientation(RectInt32 bounds, bool landscape)
        {
            int width = bounds.Width - FrameWidth;
            int height = bounds.Height - ReservedHeight;
            return landscape ? width > height : width < height;
        }

        // 高缩放的小屏幕可能容不下原最小宽度对应的竖屏高度，此时放宽短边限制。
        internal int MinimumWidth
        {
            get
            {
                var width = Math.Min(288 * Scale, Area.Width);
                if (LockedAspect > 0)
                    width = Math.Min(width, FrameWidth + Math.Max(1, Area.Height - ReservedHeight) * LockedAspect);
                return Math.Max(1, (int)width);
            }
        }

        internal int MinimumHeight
        {
            get
            {
                var height = Math.Min(212 * Scale, Area.Height);
                if (LockedAspect > 0)
                    height = Math.Min(height, ReservedHeight + Math.Max(1, Area.Width - FrameWidth) / LockedAspect);
                return Math.Max(1, (int)height);
            }
        }

        internal bool SameDisplayArea(ScreenWindowBounds saved) => Dpi == saved.Dpi &&
            Area.X == saved.WorkX && Area.Y == saved.WorkY && Area.Width == saved.WorkWidth && Area.Height == saved.WorkHeight;

        internal RectInt32 Initial(RectInt32 current, SizeInt32 video)
        {
            var connecting = video.Width == 0;
            if (connecting) video = new SizeInt32(9, 18);
            var maxWidth = Math.Min((video.Width > video.Height ? 1040 : 460) * Scale, Area.Width * 0.9 - FrameWidth);
            var maxHeight = Math.Min(860 * Scale, Area.Height * 0.9 - ReservedHeight);
            var ratio = Math.Max(0, Math.Min(maxWidth / video.Width, maxHeight / video.Height));
            var width = Math.Clamp((int)Math.Max(272 * Scale, video.Width * ratio) + FrameWidth, MinimumWidth, Area.Width);
            var height = Math.Clamp((int)(video.Height * ratio) + ReservedHeight, MinimumHeight, Area.Height);
            return Position(connecting ? Area : current, width, height);
        }

        internal RectInt32 Restore(ScreenWindowBounds saved)
        {
            var scale = (double)Dpi / saved.Dpi;
            var width = Math.Clamp((int)Math.Round(saved.Width * scale), MinimumWidth, Area.Width);
            var height = Math.Clamp((int)Math.Round(saved.Height * scale), MinimumHeight, Area.Height);
            var x = Area.X + Offset(saved.X - saved.WorkX, saved.WorkWidth - saved.Width, Area.Width - width);
            var y = Area.Y + Offset(saved.Y - saved.WorkY, saved.WorkHeight - saved.Height, Area.Height - height);
            return new RectInt32(x, y, width, height);
        }

        internal RectInt32 Fit(RectInt32 bounds, MoveSizeOperation? edge = null, bool rotating = false,
            ScreenWindowBounds? previous = null)
        {
            if (LockedAspect <= 0) return bounds;
            var w = Math.Max(1, bounds.Width - FrameWidth);
            var h = Math.Max(1, bounds.Height - ReservedHeight);
            if (edge == null && !rotating && bounds.Width <= Area.Width && bounds.Height <= Area.Height &&
                (Math.Abs(w - h * LockedAspect) <= 2 || Math.Abs(h - w / LockedAspect) <= 2)) return bounds;

            // 系统只报告最终矩形时，按改变的轴和固定边补算，单独拉宽或拉高也能放大。
            if (previous is { } saved && SameDisplayArea(saved))
            {
                if (bounds.Width != saved.Width && bounds.Height == saved.Height)
                    edge = bounds.X == saved.X ? MoveSizeOperation.SizeRight : MoveSizeOperation.SizeLeft;
                else if (bounds.Height != saved.Height && bounds.Width == saved.Width)
                    edge = bounds.Y == saved.Y ? MoveSizeOperation.SizeBottom : MoveSizeOperation.SizeTop;
            }

            // 拖单边时跟随该轴，拖角时将两轴位移投影到等比缩放方向，避免主轴来回切换。
            var requestedHeight = edge switch
            {
                MoveSizeOperation.SizeLeft or MoveSizeOperation.SizeRight => w / LockedAspect,
                MoveSizeOperation.SizeTop or MoveSizeOperation.SizeBottom => h,
                null when rotating => Math.Sqrt((double)w * h / LockedAspect),
                null => Math.Min(h, w / LockedAspect),
                _ => (w * LockedAspect + h) / (1 + LockedAspect * LockedAspect)
            };
            var lower = Math.Max(MinimumHeight - ReservedHeight, (MinimumWidth - FrameWidth) / LockedAspect);
            var upper = Math.Min(Area.Height - ReservedHeight, (Area.Width - FrameWidth) / LockedAspect);
            var videoHeight = Math.Max(0, Math.Min(upper, Math.Max(lower, requestedHeight)));
            var width = Math.Clamp((int)Math.Round(videoHeight * LockedAspect) + FrameWidth, MinimumWidth, Area.Width);
            var height = Math.Clamp((int)Math.Round(videoHeight) + ReservedHeight, MinimumHeight, Area.Height);
            return Position(bounds, width, height, edge);
        }

        private RectInt32 Position(RectInt32 bounds, int width, int height, MoveSizeOperation? edge = null)
        {
            var x = edge switch
            {
                MoveSizeOperation.SizeLeft or MoveSizeOperation.SizeTopLeft or MoveSizeOperation.SizeBottomLeft
                    => bounds.X + bounds.Width - width,
                MoveSizeOperation.SizeRight or MoveSizeOperation.SizeTopRight or MoveSizeOperation.SizeBottomRight
                    => bounds.X,
                _ => Area.X + Offset(bounds.X - Area.X, Area.Width - bounds.Width, Area.Width - width)
            };
            var y = edge switch
            {
                MoveSizeOperation.SizeTop or MoveSizeOperation.SizeTopLeft or MoveSizeOperation.SizeTopRight
                    => bounds.Y + bounds.Height - height,
                MoveSizeOperation.SizeBottom or MoveSizeOperation.SizeBottomLeft or MoveSizeOperation.SizeBottomRight
                    => bounds.Y,
                _ => Area.Y + Offset(bounds.Y - Area.Y, Area.Height - bounds.Height, Area.Height - height)
            };
            return new RectInt32(Math.Clamp(x, Area.X, Area.X + Area.Width - width),
                Math.Clamp(y, Area.Y, Area.Y + Area.Height - height), width, height);
        }

        // 缩放或换屏时保留窗口在可移动范围中的相对位置，两端始终贴边。
        private static int Offset(int offset, int previousRange, int range) => previousRange <= 0
            ? range / 2 : (int)Math.Round(Math.Clamp((double)offset / previousRange, 0, 1) * range);
    }
}
