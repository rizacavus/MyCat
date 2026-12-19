using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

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

public class PetWindow : Window
{
    private const int Columns = 4;
    private const int Rows = 8;

    private readonly string[] _sheets = { "scottish_fold.png", "orange_tabby.png" };
    private int _currentSheetIndex;

    private readonly Image _spriteImage;
    private readonly ScaleTransform _flipTransform = new(1, 1);
    private CroppedBitmap[,] _frames = new CroppedBitmap[Rows, Columns];

    private CatState _state = CatState.Idle;
    private int _frameIndex;
    private int _facing = 1; // 1 = right, -1 = left
    private bool _autoMode = true;
    private int _ticksUntilNextBehavior = 20;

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

        Title = "Desktop Cat";

        if (type == 1)
        {
            Width = 216;
            Height = 144;
        }
        else
        {
            Width = 162;
            Height = 108;
        }
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;

        Left = SystemParameters.WorkArea.Right - Width - 120 - (sheetIndex * 180);
        Top = SystemParameters.WorkArea.Bottom - Height - 10;

        _spriteImage = new Image
        {
            Stretch = Stretch.Uniform,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _flipTransform
        };
        RenderOptions.SetBitmapScalingMode(_spriteImage, BitmapScalingMode.NearestNeighbor);

        Content = _spriteImage;
        ContextMenu = BuildContextMenu();

        LoadSpriteSheet(_sheets[_currentSheetIndex]);
        UpdateFrame();

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _animTimer.Tick += (_, _) => StepAnimation();
        _animTimer.Start();

        _moveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _moveTimer.Tick += (_, _) => StepMovement();
        _moveTimer.Start();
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

        double speed = _state switch
        {
            CatState.Walk => 1.8,
            CatState.Run => 4.2,
            CatState.Jump => 2.8,
            _ => 0
        };

        if (speed == 0)
            return;

        var area = SystemParameters.WorkArea;
        double nextLeft = Left + (_facing * speed);

        if (nextLeft < area.Left)
        {
            nextLeft = area.Left;
            _facing = 1;
        }
        else if (nextLeft + Width > area.Right)
        {
            nextLeft = area.Right - Width;
            _facing = -1;
        }

        Left = nextLeft;
        _flipTransform.ScaleX = _facing;
    }

    private void PickNextBehavior()
    {
        int roll = _rng.Next(100);
        if (roll < 22) SetState(CatState.Idle, _rng.Next(10, 22));
        else if (roll < 42) { _facing = _rng.Next(2) == 0 ? -1 : 1; SetState(CatState.Walk, _rng.Next(16, 36)); }
        else if (roll < 52) { _facing = _rng.Next(2) == 0 ? -1 : 1; SetState(CatState.Run, _rng.Next(10, 20)); }
        else if (roll < 66) SetState(CatState.Sit, _rng.Next(16, 32));
        else if (roll < 78) SetState(CatState.Sleep, _rng.Next(24, 48));
        else if (roll < 86) SetState(CatState.Play, _rng.Next(12, 20));
        else if (roll < 94) SetState(CatState.Stretch, 12);
        else SetState(CatState.Jump, 8);
    }

    private void SetState(CatState state, int durationTicks = 20)
    {
        _state = state;
        _frameIndex = 0;
        _ticksUntilNextBehavior = durationTicks;
        _flipTransform.ScaleX = _facing;

        _animTimer.Interval = state switch
        {
            CatState.Run => TimeSpan.FromMilliseconds(100),
            CatState.Jump => TimeSpan.FromMilliseconds(120),
            CatState.Sleep => TimeSpan.FromMilliseconds(320),
            CatState.Sit or CatState.Idle => TimeSpan.FromMilliseconds(220),
            _ => TimeSpan.FromMilliseconds(150)
        };

        UpdateFrame();
    }

    private void UpdateFrame()
    {
        _spriteImage.Source = _frames[(int)_state, _frameIndex];
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        _pointerDown = true;
        _isDragging = false;
        _dragStartMouse = PointToScreen(e.GetPosition(this));
        _dragStartWindow = new Point(Left, Top);
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pointerDown)
            return;

        Point current = PointToScreen(e.GetPosition(this));
        double dx = current.X - _dragStartMouse.X;
        double dy = current.Y - _dragStartMouse.Y;

        if (!_isDragging && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
        {
            _isDragging = true;
            SetState(CatState.Jump, 10);
        }

        if (_isDragging)
        {
            Left = _dragStartWindow.X + dx;
            Top = _dragStartWindow.Y + dy;
        }
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerDown)
            return;

        _pointerDown = false;
        ReleaseMouseCapture();

        if (_isDragging)
        {
            _isDragging = false;
            SetState(CatState.Idle, 16);
        }
        else
        {
            // Click reaction: play or jump
            SetState(_rng.Next(2) == 0 ? CatState.Play : CatState.Jump, 12);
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
            var other = new PetWindow((_currentSheetIndex + 1) % _sheets.Length);
            other.Show();
        };
        menu.Items.Add(spawnSecond);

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

        var topItem = new MenuItem { Header = "Always on Top", IsCheckable = true, IsChecked = true };
        topItem.Click += (_, _) => Topmost = topItem.IsChecked;
        menu.Items.Add(topItem);

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => Application.Current.Shutdown();
        menu.Items.Add(exitItem);

        var sizeMenu = new MenuItem { Header = "Size" };
        foreach (var (label, scale) in new[] { ("Small", 0.4), ("Medium", 0.5), ("Large", 0.75) })
        {
            double s = scale;
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                double bottom = Top + Height;
                Width = 216 * s;
                Height = 144 * s;
                Top = bottom - Height;
            };
            sizeMenu.Items.Add(item);
        }
        menu.Items.Add(sizeMenu);


        return menu;


    }

    [STAThread]
    public static void Main()
    {
        var app = new Application();
        var scottish = new PetWindow(0,1);
        var tabby = new PetWindow(1,2);
        scottish.Show();
        tabby.Show();
        app.Run();
    }
}