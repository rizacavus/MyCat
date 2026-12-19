
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DesktopPet;

public enum CatState
{
    Idle = 0,
    Walk = 1,
    Run = 2,
    Sit = 3,
    Sleep = 4,
    Jump = 5,
    Play = 6,
    Stretch = 7
}

public enum WallSide
{
    Floor,
    LeftWall,
    RightWall
}

public class PetWindow : Window
{
    private const int Columns = 4;
    private const int Rows = 8;

    private readonly string[] _sheets = { "scottish_fold.png", "orange_tabby.png" };
    private int _currentSheetIndex;
    private readonly int _type;

    private double _baseW;
    private double _baseH;

    // Patileri görev çubuğu ve yan duvarlara tam oturtur (gerekirse 0.08 yapabilirsin)
    private const double FloorSinkRatio = 0.065;
    private const double WallSinkRatio = 0.065;
    private double FloorOffset => _baseH * FloorSinkRatio;
    private double WallOffset => _baseH * WallSinkRatio;

    private readonly Image _spriteImage;
    private readonly ScaleTransform _flipTransform = new(1, 1);
    private readonly RotateTransform _rotateTransform = new(0);
    private CroppedBitmap[,] _frames = new CroppedBitmap[Rows, Columns];

    private CatState _state = CatState.Idle;
    private WallSide _wall = WallSide.Floor;
    private int _frameIndex;
    private int _facing = 1;    // 1 = right, -1 = left
    private int _climbDir = -1; // -1 = up, 1 = down
    private bool _autoMode = true;
    private int _ticksUntilNextBehavior = 20;

    private double _vx;
    private double _vy;
    private bool _isAirborne;
    private double _targetVx;
    private const double Gravity = 0.68;

    private readonly Queue<Action> _clickReactions = new();
    private string _lastReaction = "";

    private Point _dragStartMouse;
    private Point _dragStartWindow;
    private bool _isDragging;
    private bool _pointerDown;

    private readonly Random _rng = new();
    private readonly DispatcherTimer _animTimer;
    private readonly DispatcherTimer _moveTimer;

    public PetWindow(int sheetIndex = 0, int type = 1)
    {
        _currentSheetIndex = sheetIndex % _sheets.Length;
        _type = type;

        Title = "Desktop Cat";

        // type 1 (Scottish): Medium (0.5), type 2 (Tabby): Small (0.4)
        double defaultScale = type == 1 ? 0.5 : 0.4;
        _baseW = 216 * defaultScale;
        _baseH = 144 * defaultScale;

        Width = _baseW;
        Height = _baseH;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;

        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - Width - 50 - (sheetIndex * 115));
        Top = area.Bottom - Height + FloorOffset;

        var transformGroup = new TransformGroup();
        transformGroup.Children.Add(_flipTransform);
        transformGroup.Children.Add(_rotateTransform);

        _spriteImage = new Image
        {
            Stretch = Stretch.Uniform,
            LayoutTransform = transformGroup
        };
        RenderOptions.SetBitmapScalingMode(_spriteImage, BitmapScalingMode.NearestNeighbor);

        Content = _spriteImage;
        ContextMenu = BuildContextMenu();

        LoadSpriteSheet(_sheets[_currentSheetIndex]);
        UpdateTransform();
        UpdateFrame();

        MouseLeftButtonDown += HandleMouseDown;
        MouseMove += HandleMouseMove;
        MouseLeftButtonUp += HandleMouseUp;

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.UserPreferenceChanged += OnUserPrefChanged;
        Closed += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPrefChanged;
        };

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

    private void ClampToWorkArea()
    {
        var area = SystemParameters.WorkArea;
        if (Left < area.Left - WallOffset) Left = area.Left - WallOffset;
        if (Left + Width > area.Right + WallOffset) Left = area.Right - Width + WallOffset;
        if (Top < area.Top) Top = area.Top;
        if (Top + Height > area.Bottom + FloorOffset) Top = area.Bottom - Height + FloorOffset;

        if (_wall == WallSide.Floor && !_isDragging && Top + Height < area.Bottom + FloorOffset - 2)
            _isAirborne = true;
    }

    private void LoadSpriteSheet(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, fileName);
        if (!File.Exists(path))
        {
            MessageBox.Show($"Missing sprite sheet:\n{path}", "Desktop Cat",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Application.Current.Shutdown();
            return;
        }

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        bitmap.Freeze();

        int cellW = bitmap.PixelWidth / Columns;
        int cellH = bitmap.PixelHeight / Rows;

        var sliced = new CroppedBitmap[Rows, Columns];
        for (int r = 0; r < Rows; r++)
        {
            for (int c = 0; c < Columns; c++)
            {
                var crop = new CroppedBitmap(bitmap, new Int32Rect(c * cellW, r * cellH, cellW, cellH));
                crop.Freeze();
                sliced[r, c] = crop;
            }
        }

        _frames = sliced;
        _frameIndex = 0;
    }

    private void StepAnimation()
    {
        _frameIndex = (_frameIndex + 1) % Columns;
        UpdateFrame();

        if (!_autoMode || _isDragging)
            return;

        if (--_ticksUntilNextBehavior <= 0)
            PickNextBehavior();
    }

    private void StepMovement()
    {
        if (_isDragging)
            return;

        var area = SystemParameters.WorkArea;
        double floorY = area.Bottom - Height + FloorOffset;

        if (_wall != WallSide.Floor)
        {
            double climbSpeed = _state == CatState.Run ? 2.6 : 1.5;
            Left = _wall == WallSide.LeftWall ? area.Left - WallOffset : area.Right - Width + WallOffset;

            if (_state == CatState.Walk || _state == CatState.Run)
            {
                Top += _climbDir * climbSpeed;

                if (Top <= area.Top)
                {
                    Top = area.Top;
                    _climbDir = 1;
                }
                else if (Top >= floorY)
                {
                    Top = floorY;
                    DetachToFloor();
                }
            }

            UpdateTransform();
            return;
        }

        if (_isAirborne)
        {
            _vy += Gravity;
            Left += _vx;
            Top += _vy;

            if (Left <= area.Left)
            {
                Left = area.Left;
                if (_rng.Next(100) < 45 && Top < floorY - 30)
                {
                    AttachToWall(WallSide.LeftWall, -1);
                    return;
                }
                _vx = Math.Abs(_vx) * 0.5;
                _facing = 1;
            }
            else if (Left + Width >= area.Right)
            {
                Left = area.Right - Width;
                if (_rng.Next(100) < 45 && Top < floorY - 30)
                {
                    AttachToWall(WallSide.RightWall, -1);
                    return;
                }
                _vx = -Math.Abs(_vx) * 0.5;
                _facing = -1;
            }

            if (Top >= floorY)
            {
                Top = floorY;
                _vy = 0;
                _vx *= 0.3;
                _isAirborne = false;
                if (_state == CatState.Jump)
                    SetState(CatState.Idle, _rng.Next(6, 12));
            }

            UpdateTransform();
            return;
        }

        if (Top < floorY - 2)
        {
            _isAirborne = true;
            return;
        }

        Top = floorY;
        _targetVx = _state switch
        {
            CatState.Walk => _facing * 1.4,
            CatState.Run => _facing * 3.9,
            _ => 0
        };

        _vx += (_targetVx - _vx) * 0.16;
        if (Math.Abs(_vx) < 0.05 && _targetVx == 0)
            _vx = 0;

        Left += _vx;

        if (Left <= area.Left)
        {
            Left = area.Left;
            if ((_state == CatState.Walk || _state == CatState.Run) && _rng.Next(100) < 45)
            {
                AttachToWall(WallSide.LeftWall, -1);
                return;
            }
            _facing = 1;
            _vx = 0;
        }
        else if (Left + Width >= area.Right)
        {
            Left = area.Right - Width;
            if ((_state == CatState.Walk || _state == CatState.Run) && _rng.Next(100) < 45)
            {
                AttachToWall(WallSide.RightWall, -1);
                return;
            }
            _facing = -1;
            _vx = 0;
        }

        UpdateTransform();
    }

    private void AttachToWall(WallSide side, int climbDir)
    {
        var area = SystemParameters.WorkArea;
        _wall = side;
        _climbDir = climbDir;
        _isAirborne = false;
        _vx = 0;
        _vy = 0;

        Width = _baseH;
        Height = _baseW;

        Left = side == WallSide.LeftWall ? area.Left - WallOffset : area.Right - Width + WallOffset;
        Top = Math.Clamp(Top, area.Top, area.Bottom - Height + FloorOffset);
        SetState(_rng.Next(2) == 0 ? CatState.Walk : CatState.Run, _rng.Next(18, 38));
        UpdateTransform();
    }

    private void DetachToFloor()
    {
        var area = SystemParameters.WorkArea;
        _wall = WallSide.Floor;

        Width = _baseW;
        Height = _baseH;

        _facing = Left < (area.Left + area.Right) / 2 ? 1 : -1;
        Left = Math.Clamp(Left, area.Left, area.Right - Width);
        Top = area.Bottom - Height + FloorOffset;
        UpdateTransform();
        SetState(CatState.Idle, _rng.Next(10, 18));
    }

    private void JumpOffWall()
    {
        _facing = _wall == WallSide.LeftWall ? 1 : -1;
        _wall = WallSide.Floor;

        Width = _baseW;
        Height = _baseH;

        _isAirborne = true;
        _vx = _facing * 4.2;
        _vy = -7.5;
        SetState(CatState.Jump, 14);
        UpdateTransform();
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
            if (wRoll < 35)
            {
                _climbDir = -1;
                SetState(CatState.Run, _rng.Next(14, 28));
            }
            else if (wRoll < 65)
            {
                _climbDir = 1;
                SetState(CatState.Walk, _rng.Next(16, 32));
            }
            else if (wRoll < 80)
            {
                SetState(CatState.Idle, _rng.Next(8, 16));
            }
            else
            {
                JumpOffWall();
            }
            return;
        }

        int roll = _rng.Next(100);
        if (roll < 20) SetState(CatState.Idle, _rng.Next(10, 22));
        else if (roll < 38) { _facing = _rng.Next(2) == 0 ? -1 : 1; SetState(CatState.Walk, _rng.Next(18, 38)); }
        else if (roll < 48) { _facing = _rng.Next(2) == 0 ? -1 : 1; SetState(CatState.Run, _rng.Next(10, 20)); }
        else if (roll < 62) SetState(CatState.Sit, _rng.Next(16, 32));
        else if (roll < 74) SetState(CatState.Sleep, _rng.Next(24, 46));
        else if (roll < 83) SetState(CatState.Play, _rng.Next(10, 18));
        else if (roll < 92) SetState(CatState.Stretch, 12);
        else DoJump(_rng.Next(15, 38) / 10.0, -(_rng.Next(85, 118) / 10.0));
    }

    private void TriggerNextClickReaction()
    {
        if (_clickReactions.Count == 0)
        {
            var pool = new List<(string Name, Action Run)>
            {
                ("Jump", () => DoJump(2.4, -11.2)),
                ("Play", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.Play, 14); }),
                ("Stretch", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.Stretch, 14); }),
                ("Zoomie", () =>
                {
                    if (_wall != WallSide.Floor) JumpOffWall();
                    _facing = _rng.Next(2) == 0 ? -1 : 1;
                    SetState(CatState.Run, 18);
                }),
                ("Sit", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.Sit, 20); }),
                ("Sleep", () => { if (_wall != WallSide.Floor) JumpOffWall(); else SetState(CatState.Sleep, 24); }),
                ("Climb", () =>
                {
                    var area = SystemParameters.WorkArea;
                    if (_wall != WallSide.Floor) JumpOffWall();
                    else
                    {
                        var nearest = (Left - area.Left) < (area.Right - (Left + Width))
                            ? WallSide.LeftWall
                            : WallSide.RightWall;
                        _facing = nearest == WallSide.LeftWall ? -1 : 1;
                        if (Math.Abs(Left - area.Left) < 90 || Math.Abs(area.Right - (Left + Width)) < 90)
                            AttachToWall(nearest, -1);
                        else
                            SetState(CatState.Run, 22);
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

        _clickReactions.Dequeue().Invoke();
    }

    private void SetState(CatState state, int durationTicks = 20)
    {
        _state = state;
        _frameIndex = 0;
        _ticksUntilNextBehavior = durationTicks;

        _animTimer.Interval = state switch
        {
            CatState.Run => TimeSpan.FromMilliseconds(95),
            CatState.Jump => TimeSpan.FromMilliseconds(115),
            CatState.Sleep => TimeSpan.FromMilliseconds(320),
            CatState.Sit or CatState.Idle => TimeSpan.FromMilliseconds(220),
            _ => TimeSpan.FromMilliseconds(150)
        };

        UpdateTransform();
        UpdateFrame();
    }

    private void UpdateTransform()
    {
        if (_wall == WallSide.Floor)
        {
            _flipTransform.ScaleX = _facing;
            _rotateTransform.Angle = 0;
        }
        else if (_wall == WallSide.RightWall)
        {
            _flipTransform.ScaleX = _climbDir < 0 ? 1 : -1;
            _rotateTransform.Angle = -90;
        }
        else
        {
            _flipTransform.ScaleX = _climbDir < 0 ? -1 : 1;
            _rotateTransform.Angle = 90;
        }
    }

    private void UpdateFrame()
    {
        _spriteImage.Source = _frames[(int)_state, _frameIndex];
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
            _isAirborne = false;
            _vx = 0;
            _vy = 0;
            Width = _baseW;
            Height = _baseH;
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
            if (Left <= area.Left + 16)
                AttachToWall(WallSide.LeftWall, -1);
            else if (Left + Width >= area.Right - 16)
                AttachToWall(WallSide.RightWall, -1);
            else
                _isAirborne = Top + Height < area.Bottom + FloorOffset - 2;
        }
        else
        {
            TriggerNextClickReaction();
        }
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();

        var switchItem = new MenuItem { Header = "Switch Cat" };
        switchItem.Click += (_, _) =>
        {
            _currentSheetIndex = (_currentSheetIndex + 1) % _sheets.Length;
            LoadSpriteSheet(_sheets[_currentSheetIndex]);
            UpdateFrame();
        };
        menu.Items.Add(switchItem);

        var spawnSecond = new MenuItem { Header = "Spawn Other Cat" };
        spawnSecond.Click += (_, _) =>
        {
            var other = new PetWindow((_currentSheetIndex + 1) % _sheets.Length, _type == 1 ? 2 : 1);
            other.Show();
        };
        menu.Items.Add(spawnSecond);

        var climbItem = new MenuItem { Header = "Climb Nearest Wall" };
        climbItem.Click += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            var side = (Left - area.Left) < (area.Right - (Left + Width))
                ? WallSide.LeftWall
                : WallSide.RightWall;
            AttachToWall(side, -1);
        };
        menu.Items.Add(climbItem);

        menu.Items.Add(new Separator());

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
                SetState(s);
            };
            animMenu.Items.Add(item);
        }
        menu.Items.Add(animMenu);

        var sizeMenu = new MenuItem { Header = "Size" };
        foreach (var (label, scale) in new[] { ("Small", 0.4), ("Medium", 0.5), ("Large", 0.75) })
        {
            double s = scale;
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                double bottom = Top + Height;
                _baseW = 216 * s;
                _baseH = 144 * s;
                if (_wall == WallSide.Floor)
                {
                    Width = _baseW;
                    Height = _baseH;
                }
                else
                {
                    Width = _baseH;
                    Height = _baseW;
                }
                Top = bottom - Height;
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
