using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DesktopPet;

public enum CatState
{
    Idle,
    Walk,
    Run,
    Sit,
    Sleep,
    Jump,
    Play,
    Stretch,
    Scratch,
    TreeClimb,
    StandSwat,
    CrabWalk,
    Lick
}

public enum WallSide
{
    Floor,
    LeftWall,
    RightWall
}

public enum SocialRole
{
    None,
    ChaseRunner,
    ChaseChaser,
    MeetToSwat,
    MeetToGroom,
    MeetToSleep,
    CrabShow
}

public sealed class AnimSet
{
    public CroppedBitmap[] Frames { get; init; } = Array.Empty<CroppedBitmap>();
    public double MaxW { get; init; }
    public double MaxH { get; init; }
}

public class PetWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private const int Columns = 4;

    private static readonly List<PetWindow> AllCats = new();
    private static readonly string[] MainSheets = { "scottish_fold.png", "orange_tabby.png" };
    private static readonly string[] ExtraSheets = { "scottish_fold_extra.png", "orange_tabby_extra.png" };

    private int _currentSheetIndex;
    private readonly int _type;
    private double _scale;

    private readonly Dictionary<CatState, AnimSet> _anims = new();
    private readonly Image _spriteImage;
    private readonly ScaleTransform _flipTransform = new(1, 1);

    private CatState _state = CatState.Idle;
    private WallSide _wall = WallSide.Floor;
    private SocialRole _social = SocialRole.None;
    private PetWindow? _partner;

    private int _frameIndex;
    private int _facing = 1;    // 1 = right, -1 = left
    private int _climbDir = -1; // -1 = up, 1 = down
    private bool _autoMode = true;
    private int _ticksUntilNextBehavior = 18;
    private int _socialCooldown = 28;

    private double _vx;
    private double _vy;
    private bool _isAirborne;
    private const double Gravity = 0.68;

    private readonly Queue<Action> _clickReactions = new();
    private string _lastReaction = "";

    private Point _dragStartMouse;
    private Point _dragStartWindow;
    private bool _isDragging;
    private bool _pointerDown;
    private bool _socialArrived;

    private readonly Random _rng = new();
    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _moveTimer;

    public PetWindow(int sheetIndex = 0, int type = 1)
    {
        _currentSheetIndex = sheetIndex % MainSheets.Length;
        _type = type;
        // Kırpılmış gerçek piksel boyutuna göre: Scottish = Orta (0.52), Tabby = Küçük (0.42)
        // Scottish = Small (0.36), Tabby = Tiny (0.28)
        _scale = type == 1 ? 0.32 : 0.24;
        Title = "Aslan ve Mısır";
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW);
        };
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;

        _spriteImage = new Image
        {
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _flipTransform
        };
        RenderOptions.SetBitmapScalingMode(_spriteImage, BitmapScalingMode.NearestNeighbor);

        Content = _spriteImage;
        ContextMenu = BuildContextMenu();

        LoadAllAnimations(_currentSheetIndex);
        ApplyStateSizeAndAnchor(CatState.Idle);

        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - Width - 50 - (sheetIndex * 115));
        Top = area.Bottom - Height;

        AllCats.Add(this);
        Closed += (_, _) =>
        {
            AllCats.Remove(this);
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPrefChanged;
        };

        MouseLeftButtonDown += HandleMouseDown;
        MouseMove += HandleMouseMove;
        MouseLeftButtonUp += HandleMouseUp;

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.UserPreferenceChanged += OnUserPrefChanged;

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _animTimer.Tick += (_, _) => StepAnimation();
        _animTimer.Start();

        _moveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(22) };
        _moveTimer.Tick += (_, _) => StepMovement();
        _moveTimer.Start();
    }

    private void OnDisplayChanged(object? sender, EventArgs e) => Dispatcher.Invoke(ClampToWorkArea);

    private void OnUserPrefChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.Desktop)
            Dispatcher.Invoke(ClampToWorkArea);
    }

    private double GetFloorY(Rect area) => area.Bottom - Height;

    private void ApplyStateSizeAndAnchor(CatState state)
    {
        var anim = _anims[state];
        double oldBottom = Top + Height;
        double oldCenterX = Left + Width / 2.0;

        double targetW = anim.MaxW * _scale;
        double targetH = anim.MaxH * _scale;

        Width = Math.Max(20, targetW);
        Height = Math.Max(20, targetH);

        if (_wall == WallSide.LeftWall)
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left;
            Top = Math.Clamp(oldBottom - Height, area.Top, area.Bottom - Height);
        }
        else if (_wall == WallSide.RightWall)
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - Width;
            Top = Math.Clamp(oldBottom - Height, area.Top, area.Bottom - Height);
        }
        else if (!_isAirborne && !_isDragging && IsLoaded)
        {
            var area = SystemParameters.WorkArea;
            Top = GetFloorY(area);
            Left = Math.Clamp(oldCenterX - Width / 2.0, area.Left, area.Right - Width);
        }
        else if (IsLoaded)
        {
            Top = oldBottom - Height;
        }
    }

    private void ClampToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (Left < area.Left) Left = area.Left;
        if (Left + Width > area.Right) Left = area.Right - Width;
        if (Top < area.Top) Top = area.Top;
        if (Top + Height > area.Bottom) Top = area.Bottom - Height;

        if (_wall == WallSide.Floor && !_isDragging && Top < GetFloorY(area) - 2)
            _isAirborne = true;
    }

    private BitmapSource LoadBitmap(string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resName = Array.Find(
            asm.GetManifestResourceNames(),
            n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;

        if (resName != null)
        {
            using Stream stream = asm.GetManifestResourceStream(resName)!;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
        }
        else
        {
            string path = Path.Combine(AppContext.BaseDirectory, fileName);
            if (!File.Exists(path))
            {
                MessageBox.Show($"Missing sprite sheet:\n{fileName}", "Desktop Cat",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                Application.Current.Shutdown();
                throw new FileNotFoundException(fileName);
            }
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
        }

        bitmap.Freeze();
        return bitmap;
    }

    // PNG içindeki gerçek yatay şeffaf boşlukları otomatik bularak kesintisiz satırlara böler
    private static List<(int Y0, int Y1)> DetectRowBands(BitmapSource sheet, int expectedRows)
    {
        int w = sheet.PixelWidth;
        int h = sheet.PixelHeight;
        int stride = w * 4;
        var pixels = new byte[stride * h];
        var converted = new FormatConvertedBitmap(sheet, PixelFormats.Bgra32, null, 0);
        converted.CopyPixels(pixels, stride, 0);

        var bands = new List<(int Y0, int Y1)>();
        bool inBand = false;
        int startY = 0;

        for (int y = 0; y < h; y++)
        {
            bool hasOpaque = false;
            int rowStart = y * stride;
            for (int x = 0; x < w; x++)
            {
                if (pixels[rowStart + x * 4 + 3] > 20)
                {
                    hasOpaque = true;
                    break;
                }
            }

            if (hasOpaque && !inBand)
            {
                startY = y;
                inBand = true;
            }
            else if (!hasOpaque && inBand)
            {
                if (y - startY > 20)
                    bands.Add((startY, y));
                inBand = false;
            }
        }

        if (inBand && h - startY > 20)
            bands.Add((startY, h));

        // Beklenen satır sayısına ulaşamazsa eşit ızgaraya geri dön
        if (bands.Count != expectedRows)
        {
            bands.Clear();
            int ch = h / expectedRows;
            for (int r = 0; r < expectedRows; r++)
                bands.Add((r * ch, (r + 1) * ch));
        }

        return bands;
    }

    // Tek bir hücredeki şeffaf kenar boşluklarını tamamen kırpar (0 px boşluk!)
    private static CroppedBitmap TrimFrame(BitmapSource sheet, int x0, int y0, int cw, int ch)
    {
        var converted = new FormatConvertedBitmap(sheet, PixelFormats.Bgra32, null, 0);
        int stride = cw * 4;
        var pixels = new byte[stride * ch];
        converted.CopyPixels(new Int32Rect(x0, y0, cw, ch), pixels, stride, 0);

        int minX = cw, maxX = -1, minY = ch, maxY = -1;
        for (int y = 0; y < ch; y++)
        {
            int rowStart = y * stride;
            for (int x = 0; x < cw; x++)
            {
                if (pixels[rowStart + x * 4 + 3] > 20)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            var fallback = new CroppedBitmap(sheet, new Int32Rect(x0, y0, cw, ch));
            fallback.Freeze();
            return fallback;
        }

        var crop = new CroppedBitmap(
            sheet,
            new Int32Rect(x0 + minX, y0 + minY, maxX - minX + 1, maxY - minY + 1));
        crop.Freeze();
        return crop;
    }

    private static AnimSet SliceBand(BitmapSource sheet, (int Y0, int Y1) band)
    {
        int colW = sheet.PixelWidth / Columns;
        int bandH = band.Y1 - band.Y0;

        var frames = new CroppedBitmap[Columns];
        double maxW = 0, maxH = 0;

        for (int c = 0; c < Columns; c++)
        {
            var trimmed = TrimFrame(sheet, c * colW, band.Y0, colW, bandH);
            frames[c] = trimmed;
            if (trimmed.PixelWidth > maxW) maxW = trimmed.PixelWidth;
            if (trimmed.PixelHeight > maxH) maxH = trimmed.PixelHeight;
        }

        return new AnimSet
        {
            Frames = frames,
            MaxW = maxW,
            MaxH = maxH
        };
    }

    private void LoadAllAnimations(int sheetIndex)
    {
        var main = LoadBitmap(MainSheets[sheetIndex]);
        var extra = LoadBitmap(ExtraSheets[sheetIndex]);

        var mainBands = DetectRowBands(main, 8);
        var extraBands = DetectRowBands(extra, 6);

        _anims.Clear();

        // Ana sayfa (8 satır x 4 sütun)
        _anims[CatState.Idle] = SliceBand(main, mainBands[0]);
        _anims[CatState.Run] = SliceBand(main, mainBands[2]);
        _anims[CatState.Sit] = SliceBand(main, mainBands[3]);
        _anims[CatState.Sleep] = SliceBand(main, mainBands[4]);
        _anims[CatState.Jump] = SliceBand(main, mainBands[5]);
        _anims[CatState.Play] = SliceBand(main, mainBands[6]);
        _anims[CatState.Stretch] = SliceBand(main, mainBands[7]);

        // Ekstra sayfa (6 satır x 4 sütun — otomatik satır bulma + kenar kırpma)
        _anims[CatState.Walk] = SliceBand(extra, extraBands[0]);       // Düzeltilmiş yürüyüş + kuyruk
        _anims[CatState.Scratch] = SliceBand(extra, extraBands[1]);    // Duvar / tırmıklama tahtası
        _anims[CatState.TreeClimb] = SliceBand(extra, extraBands[2]);  // Ağaca tırmanma
        _anims[CatState.StandSwat] = SliceBand(extra, extraBands[3]);  // İki ayak üstü pati atma
        _anims[CatState.CrabWalk] = SliceBand(extra, extraBands[4]);   // Sırt kabartıp yan yürüme
        _anims[CatState.Lick] = SliceBand(extra, extraBands[5]);       // Yalama / sevgi

        _frameIndex = 0;
        UpdateFrame();
    }

    private void StepAnimation()
    {
        _frameIndex = (_frameIndex + 1) % Columns;
        UpdateFrame();

        if (!_autoMode || _isDragging)
            return;

        if (_socialCooldown > 0)
            _socialCooldown--;

        if (--_ticksUntilNextBehavior <= 0)
        {
            if (_social != SocialRole.None)
                FinishSocialInteraction();
            else
                PickNextBehavior();
        }
    }

    private void StepMovement()
    {
        if (_isDragging)
            return;

        var area = SystemParameters.WorkArea;
        double floorY = GetFloorY(area);

        if (_social != SocialRole.None && _partner != null && AllCats.Contains(_partner))
        {
            StepSocialMovement();
        }

        // 1. Dikey tırmanma / duvar tırmıklama (0 px boşluk!)
        if (_wall != WallSide.Floor)
        {
            Left = _wall == WallSide.LeftWall ? area.Left : area.Right - Width;
            _facing = _wall == WallSide.LeftWall ? -1 : 1;

            if (_state == CatState.TreeClimb)
            {
                Top += _climbDir * 2.1;
                if (Top <= area.Top + 2)
                {
                    Top = area.Top + 2;
                    _climbDir = 1;
                }
                else if (Top >= floorY)
                {
                    Top = floorY;
                    DetachToFloor();
                }
            }
            else if (_state == CatState.Scratch)
            {
                Top = floorY;
            }

            _flipTransform.ScaleX = _facing;
            return;
        }

        // 2. Havada (zıplama / düşme)
        if (_isAirborne)
        {
            _vy += Gravity;
            Left += _vx;
            Top += _vy;

            if (Left <= area.Left)
            {
                Left = area.Left;
                _vx = Math.Abs(_vx) * 0.45;
                _facing = 1;
            }
            else if (Left + Width >= area.Right)
            {
                Left = area.Right - Width;
                _vx = -Math.Abs(_vx) * 0.45;
                _facing = -1;
            }

            if (Top >= floorY)
            {
                Top = floorY;
                _vy = 0;
                _vx *= 0.25;
                _isAirborne = false;
                if (_state == CatState.Jump)
                    SetState(CatState.Idle, _rng.Next(6, 12));
            }

            _flipTransform.ScaleX = _facing;
            return;
        }

        // 3. Yerde hareket
        if (Top < floorY - 2)
        {
            _isAirborne = true;
            return;
        }

        Top = floorY;

        double targetVx = _state switch
        {
            CatState.Walk => _facing * 1.45,
            CatState.CrabWalk => _facing * 1.9,
            CatState.Run => _facing * (_social == SocialRole.ChaseChaser ? 4.3 : _social == SocialRole.ChaseRunner ? 4.1 : 3.8),
            _ => 0
        };

        _vx += (targetVx - _vx) * 0.18;
        if (Math.Abs(_vx) < 0.05 && targetVx == 0)
            _vx = 0;

        Left += _vx;

        if (Left <= area.Left)
        {
            Left = area.Left;
            if (_social == SocialRole.None && (_state == CatState.Walk || _state == CatState.Run))
            {
                int edgeRoll = _rng.Next(100);
                if (edgeRoll < 40)
                {
                    AttachToWall(WallSide.LeftWall, CatState.Scratch);
                    return;
                }
                if (edgeRoll < 75)
                {
                    AttachToWall(WallSide.LeftWall, CatState.TreeClimb);
                    return;
                }
            }
            _facing = 1;
            _vx = 0;
        }
        else if (Left + Width >= area.Right)
        {
            Left = area.Right - Width;
            if (_social == SocialRole.None && (_state == CatState.Walk || _state == CatState.Run))
            {
                int edgeRoll = _rng.Next(100);
                if (edgeRoll < 40)
                {
                    AttachToWall(WallSide.RightWall, CatState.Scratch);
                    return;
                }
                if (edgeRoll < 75)
                {
                    AttachToWall(WallSide.RightWall, CatState.TreeClimb);
                    return;
                }
            }
            _facing = -1;
            _vx = 0;
        }

        _flipTransform.ScaleX = _facing;
    }
    private void StepSocialMovement()
    {
        if (_partner == null)
            return;

        double myCenter = Left + Width / 2.0;
        double pCenter = _partner.Left + _partner.Width / 2.0;
        double dist = pCenter - myCenter;
        double absDist = Math.Abs(dist);
        double closeGap = (Width + _partner.Width) * 0.45 + 16;

        switch (_social)
        {
            case SocialRole.ChaseChaser:
                _facing = dist >= 0 ? 1 : -1;
                if (_state != CatState.Run) SetState(CatState.Run, 26);
                break;

            case SocialRole.ChaseRunner:
                if (absDist < 220)
                    _facing = dist >= 0 ? -1 : 1;
                if (_state != CatState.Run) SetState(CatState.Run, 26);
                break;

            case SocialRole.MeetToSwat:
            case SocialRole.MeetToGroom:
            case SocialRole.MeetToSleep:
                _facing = dist >= 0 ? 1 : -1;
                CatState targetState = _social switch
                {
                    SocialRole.MeetToSwat => CatState.StandSwat,
                    SocialRole.MeetToGroom => CatState.Lick,
                    _ => CatState.Sleep
                };
                CatState moveState = _social == SocialRole.MeetToSwat ? CatState.Run : CatState.Walk;
                int holdTicks = _social == SocialRole.MeetToSleep ? 46 : (_social == SocialRole.MeetToGroom ? 24 : 18);

                if (!_socialArrived && absDist > closeGap)
                {
                    if (_state != moveState)
                        SetState(moveState, 34);
                }
                else
                {
                    // Bir kez yan yana gelince süre bitene kadar animasyonu kilitle
                    _socialArrived = true;
                    if (_state != targetState)
                        SetState(targetState, holdTicks);
                }
                break;

            case SocialRole.CrabShow:
                _facing = dist >= 0 ? -1 : 1;
                if (_state != CatState.CrabWalk)
                    SetState(CatState.CrabWalk, 18);
                break;
        }
    }

    private void StartRandomSocialInteraction()
    {
        var other = AllCats.FirstOrDefault(c => c != this && c._wall == WallSide.Floor && !c._isDragging && c._social == SocialRole.None);
        if (other == null)
            return;

        _socialArrived = false;
        other._socialArrived = false;
        _partner = other;
        other._partner = this;
        _socialCooldown = 45;
        other._socialCooldown = 45;

        int mode = _rng.Next(5);
        switch (mode)
        {
            case 0:
                _social = SocialRole.ChaseChaser;
                other._social = SocialRole.ChaseRunner;
                SetState(CatState.Run, 24);
                other.SetState(CatState.Run, 24);
                break;

            case 1:
                _social = SocialRole.MeetToSwat;
                other._social = SocialRole.MeetToSwat;
                SetState(CatState.Run, 28);
                other.SetState(CatState.Walk, 28);
                break;

            case 2:
                _social = SocialRole.CrabShow;
                other._social = SocialRole.CrabShow;
                SetState(CatState.CrabWalk, 18);
                other.SetState(CatState.Sit, 18);
                break;

            case 3:
                _social = SocialRole.MeetToGroom;
                other._social = SocialRole.MeetToGroom;
                SetState(CatState.Walk, 34);
                other.SetState(CatState.Walk, 34);
                break;

            default:
                _social = SocialRole.MeetToSleep;
                other._social = SocialRole.MeetToSleep;
                SetState(CatState.Walk, 46);
                other.SetState(CatState.Walk, 46);
                break;
        }
    }

    private void FinishSocialInteraction()
    {
        var p = _partner;
        _social = SocialRole.None;
        _partner = null;


        _socialArrived = false;
        if (p != null)
        {
            p._socialArrived = false;
            p._social = SocialRole.None;
            p._partner = null;
            p.SetState(CatState.Idle, _rng.Next(8, 16));

            _socialArrived = false;
            if (p != null) p._socialArrived = false;
        }

        SetState(CatState.Idle, _rng.Next(8, 16));
    }

    private void AttachToWall(WallSide side, CatState wallState)
    {
        var area = SystemParameters.WorkArea;
        _social = SocialRole.None;
        _partner = null;
        _wall = side;
        _climbDir = -1;
        _isAirborne = false;
        _vx = 0;
        _vy = 0;
        _facing = side == WallSide.LeftWall ? -1 : 1;

        SetState(wallState, wallState == CatState.Scratch ? _rng.Next(12, 22) : _rng.Next(22, 42));

        Left = side == WallSide.LeftWall ? area.Left : area.Right - Width;
        Top = wallState == CatState.Scratch ? GetFloorY(area) : Math.Clamp(Top, area.Top, GetFloorY(area));
        _flipTransform.ScaleX = _facing;
    }

    private void DetachToFloor()
    {
        var area = SystemParameters.WorkArea;
        _wall = WallSide.Floor;
        _facing = Left < (area.Left + area.Right) / 2 ? 1 : -1;
        SetState(CatState.Idle, _rng.Next(10, 18));
        Left = Math.Clamp(Left, area.Left, area.Right - Width);
        Top = GetFloorY(area);
        _flipTransform.ScaleX = _facing;
    }

    private void JumpOffWall()
    {
        _facing = _wall == WallSide.LeftWall ? 1 : -1;
        _wall = WallSide.Floor;
        _isAirborne = true;
        _vx = _facing * 4.2;
        _vy = -7.5;
        SetState(CatState.Jump, 14);
    }

    private void DoJump(double horizontalSpeed = 2.6, double jumpPower = -10.5)
    {
        if (_wall != WallSide.Floor)
        {
            JumpOffWall();
            return;
        }

        _isAirborne = true;
        _vx = _facing * horizontalSpeed;
        _vy = jumpPower;
        SetState(CatState.Jump, 14);
    }

    private void PickNextBehavior()
    {
        if (_wall != WallSide.Floor)
        {
            int wRoll = _rng.Next(100);
            if (_state == CatState.Scratch)
            {
                if (wRoll < 55) SetState(CatState.TreeClimb, _rng.Next(18, 36));
                else DetachToFloor();
            }
            else if (wRoll < 40)
            {
                _climbDir = -1;
                SetState(CatState.TreeClimb, _rng.Next(14, 28));
            }
            else if (wRoll < 75)
            {
                _climbDir = 1;
                SetState(CatState.TreeClimb, _rng.Next(16, 30));
            }
            else
            {
                JumpOffWall();
            }
            return;
        }

        if (AllCats.Count >= 2 && _socialCooldown <= 0 && _rng.Next(100) < 38)
        {
            StartRandomSocialInteraction();
            return;
        }

        int roll = _rng.Next(100);
        if (roll < 16) SetState(CatState.Idle, _rng.Next(10, 20));
        else if (roll < 34) { _facing = _rng.Next(2) == 0 ? -1 : 1; SetState(CatState.Walk, _rng.Next(18, 36)); }
        else if (roll < 44) { _facing = _rng.Next(2) == 0 ? -1 : 1; SetState(CatState.Run, _rng.Next(10, 18)); }
        else if (roll < 56) SetState(CatState.Sit, _rng.Next(14, 28));
        else if (roll < 66) SetState(CatState.Sleep, _rng.Next(22, 42));
        else if (roll < 74) SetState(CatState.Play, _rng.Next(10, 18));
        else if (roll < 82) SetState(CatState.Stretch, 12);
        else if (roll < 89) SetState(CatState.StandSwat, 12);
        else if (roll < 94) { _facing = _rng.Next(2) == 0 ? -1 : 1; SetState(CatState.CrabWalk, 14); }
        else DoJump(_rng.Next(15, 38) / 10.0, -(_rng.Next(85, 118) / 10.0));
    }

    private void TriggerNextClickReaction()
    {
        if (_clickReactions.Count == 0)
        {
            var pool = new List<(string Name, Action Run)>
            {
                ("Jump", () => DoJump(2.4, -11.2)),
                ("StandSwat", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.StandSwat, 14); }),
                ("CrabWalk", () =>
                {
                    if (_wall != WallSide.Floor) JumpOffWall();
                    _facing = _rng.Next(2) == 0 ? -1 : 1;
                    SetState(CatState.CrabWalk, 16);
                }),
                ("Lick", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.Lick, 14); }),
                ("Play", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.Play, 14); }),
                ("Stretch", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.Stretch, 14); }),
                ("Zoomie", () =>
                {
                    if (_wall != WallSide.Floor) JumpOffWall();
                    _facing = _rng.Next(2) == 0 ? -1 : 1;
                    SetState(CatState.Run, 18);
                }),
                ("ScratchOrClimb", () =>
                    {
                        var area = SystemParameters.WorkArea;
                        bool leftIsCloser = (Left - area.Left) < (area.Right - (Left + Width));
                        double distToWall = leftIsCloser ? (Left - area.Left) : (area.Right - (Left + Width));

                        if (_wall != WallSide.Floor)
                        {
                            JumpOffWall();
                        }
                        else if (distToWall < 90)
                        {
                            // Zaten duvara yakınsa doğrudan tutunsun
                            AttachToWall(leftIsCloser ? WallSide.LeftWall : WallSide.RightWall,
                                _rng.Next(2) == 0 ? CatState.Scratch : CatState.TreeClimb);
                        }
                        else
                        {
                            // Uzaktaysa ışınlanmak yerine en yakın duvara doğru koşsun
                            _facing = leftIsCloser ? -1 : 1;
                            SetState(CatState.Run, 24);
                        }
                    })
            };

            for (int i = pool.Count - 1; i > 0; i--)
            {
                int j = _rng.Next(i + 1);
                (pool[i], pool[j]) = (pool[j], pool[i]);
            }

            if (pool[0].Name == _lastReaction && pool.Count > 1)
                (pool[0], pool[1]) = (pool[1], pool[0]);

            foreach (var r in pool)
            {
                var reaction = r;
                _clickReactions.Enqueue(() =>
                {
                    _lastReaction = reaction.Name;
                    reaction.Run();
                });
            }
        }

        _social = SocialRole.None;
        _partner = null;
        _clickReactions.Dequeue().Invoke();
    }

    private void SetState(CatState state, int durationTicks = 20)
    {
        _state = state;
        _frameIndex = 0;
        _ticksUntilNextBehavior = durationTicks;

        ApplyStateSizeAndAnchor(state);

        _animTimer.Interval = state switch
        {
            CatState.Run => TimeSpan.FromMilliseconds(95),
            CatState.Jump => TimeSpan.FromMilliseconds(115),
            CatState.TreeClimb => TimeSpan.FromMilliseconds(120),
            CatState.Scratch => TimeSpan.FromMilliseconds(125),
            CatState.StandSwat => TimeSpan.FromMilliseconds(145),
            CatState.CrabWalk => TimeSpan.FromMilliseconds(130),
            CatState.Lick => TimeSpan.FromMilliseconds(190),
            CatState.Sleep => TimeSpan.FromMilliseconds(320),
            CatState.Sit or CatState.Idle => TimeSpan.FromMilliseconds(220),
            _ => TimeSpan.FromMilliseconds(145)
        };

        _flipTransform.ScaleX = _facing;
        UpdateFrame();
    }

    private void UpdateFrame()
    {
        if (!_anims.TryGetValue(_state, out var anim))
            return;

        _spriteImage.Source = anim.Frames[_frameIndex % anim.Frames.Length];
    }

    private void HandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pointerDown = true;
        _isDragging = false;
        _dragStartMouse = PointToScreen(e.GetPosition(this));
        _dragStartWindow = new Point(Left, Top);
        CaptureMouse();
    }

    private void HandleMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pointerDown)
            return;

        Point current = PointToScreen(e.GetPosition(this));
        double dx = current.X - _dragStartMouse.X;
        double dy = current.Y - _dragStartMouse.Y;

        if (!_isDragging && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
        {
            _isDragging = true;
            _wall = WallSide.Floor;
            _social = SocialRole.None;
            _partner = null;
            _isAirborne = false;
            _vx = 0;
            _vy = 0;
            SetState(CatState.Jump, 10);
        }

        if (_isDragging)
        {
            Left = _dragStartWindow.X + dx;
            Top = _dragStartWindow.Y + dy;
        }
    }

    private void HandleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerDown)
            return;

        _pointerDown = false;
        ReleaseMouseCapture();

        var area = SystemParameters.WorkArea;
        if (_isDragging)
        {
            _isDragging = false;
            if (Left <= area.Left + 18)
                AttachToWall(WallSide.LeftWall, CatState.TreeClimb);
            else if (Left + Width >= area.Right - 18)
                AttachToWall(WallSide.RightWall, CatState.TreeClimb);
            else
                _isAirborne = Top < GetFloorY(area) - 2;
        }
        else
        {
            TriggerNextClickReaction();
        }
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();

        var interactItem = new MenuItem { Header = "Interact Now" };
        interactItem.Click += (_, _) => StartRandomSocialInteraction();
        menu.Items.Add(interactItem);

        var scratchItem = new MenuItem { Header = "Scratch Nearest Wall" };
        scratchItem.Click += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            var side = (Left - area.Left) < (area.Right - (Left + Width)) ? WallSide.LeftWall : WallSide.RightWall;
            AttachToWall(side, CatState.Scratch);
        };
        menu.Items.Add(scratchItem);

        var climbItem = new MenuItem { Header = "Climb Nearest Wall" };
        climbItem.Click += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            var side = (Left - area.Left) < (area.Right - (Left + Width)) ? WallSide.LeftWall : WallSide.RightWall;
            AttachToWall(side, CatState.TreeClimb);
        };
        menu.Items.Add(climbItem);

        menu.Items.Add(new Separator());

        var switchItem = new MenuItem { Header = "Switch Cat" };
        switchItem.Click += (_, _) =>
        {
            _currentSheetIndex = (_currentSheetIndex + 1) % MainSheets.Length;
            LoadAllAnimations(_currentSheetIndex);
            ApplyStateSizeAndAnchor(_state);
            UpdateFrame();
        };
        menu.Items.Add(switchItem);

        var autoItem = new MenuItem { Header = "Auto Wander", IsCheckable = true, IsChecked = true };
        autoItem.Click += (_, _) => _autoMode = autoItem.IsChecked;
        menu.Items.Add(autoItem);

        var animMenu = new MenuItem { Header = "Animation" };
        foreach (CatState state in Enum.GetValues<CatState>())
        {
            var s = state;
            var item = new MenuItem { Header = s.ToString() };
            item.Click += (_, _) =>
            {
                _autoMode = false;
                autoItem.IsChecked = false;
                _social = SocialRole.None;
                _partner = null;
                if (s == CatState.Scratch || s == CatState.TreeClimb)
                {
                    var area = SystemParameters.WorkArea;
                    var side = (Left - area.Left) < (area.Right - (Left + Width)) ? WallSide.LeftWall : WallSide.RightWall;
                    AttachToWall(side, s);
                }
                else
                {
                    _wall = WallSide.Floor;
                    SetState(s);
                }
            };
            animMenu.Items.Add(item);
        }
        menu.Items.Add(animMenu);

        var sizeMenu = new MenuItem { Header = "Size" };
        foreach (var (label, scale) in new[] { ("Tiny", 0.16), ("Small", 0.24), ("Medium", 0.32), ("Large", 0.40) })
        {
            double s = scale;
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                _scale = s;
                ApplyStateSizeAndAnchor(_state);
                ClampToWorkArea();
            };
            sizeMenu.Items.Add(item);
        }
        menu.Items.Add(sizeMenu);

        var topItem = new MenuItem { Header = "Always on Top", IsCheckable = true, IsChecked = true };
        topItem.Click += (_, _) => Topmost = topItem.IsChecked;
        menu.Items.Add(topItem);

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => Application.Current.Shutdown();
        menu.Items.Add(exitItem);

        return menu;
    }

    [STAThread]
    public static void Main()
    {
        var app = new Application();
        var scottish = new PetWindow(0, 1);
        var tabby = new PetWindow(1, 2);
        scottish.Show();
        tabby.Show();
        app.Run();
    }
}