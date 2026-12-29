using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Net.NetworkInformation;
using System.Windows.Interop;
using System.Windows.Threading;
using WinBoost.Services;
using AuditResult   = WinBoost.Services.AuditResult;
using StateSnapshot = WinBoost.Services.StateSnapshot;
using ThermalStatus = WinBoost.Services.ThermalStatus;
using ProcessEntry   = WinBoost.Services.ProcessEntry;
using ProblemDevice  = WinBoost.Services.ProblemDevice;
using DetectedApp    = WinBoost.Services.DetectedApp;
using BackupSessionInfo = WinBoost.Services.BackupSessionInfo;

namespace WinBoost;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly DispatcherTimer _monitorTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    // ── Historial para los graficos de fondo de Home (prompt 99) ──────────────────────────────
    // 60 muestras por metrica = 60 s de historia con el tick de 1 s que ya existia. Son ~480 bytes
    // por serie: el corte 96 ya habia confirmado que el costo es despreciable y que los valores
    // se venian calculando y descartando. Los buffers NO se reinician al cambiar de pestaña -- el
    // timer corre desde el arranque en todas, asi que al entrar a Home suele haber historia.
    private const int    HistoryCapacity    = 60;
    // Piso de la auto-escala del grafico de red, en bytes/s. Sin piso, con la red en reposo unos
    // pocos KB/s se amplifican hasta llenar la card y parecen actividad intensa. 128 KB/s (~1 Mbps)
    // deja el reposo como una linea plana y solo empieza a escalar con trafico real.
    private const double NetScaleFloorBytes = 128 * 1024;

    private readonly MetricHistory _histCpu     = new();
    private readonly MetricHistory _histRam     = new();
    private readonly MetricHistory _histGpu     = new();
    private readonly MetricHistory _histNetDown = new();
    private readonly MetricHistory _histNetUp   = new();

    private readonly AreaChart _chartCpuArea;
    private readonly AreaChart _chartRamArea;
    private readonly AreaChart _chartGpuArea;
    private readonly AreaChart _chartNetDownArea;
    private readonly AreaChart _chartNetUpArea;

    // Contadores acumulados del tick anterior. -1 = todavia sin linea base (primer tick, o
    // adaptadores caidos). Solo los toca ReadNetThroughput, que corre dentro del Task.Run de
    // ReadMetrics -- mismo criterio que _prevIdle/_prevKernel/_prevUser del calculo de CPU.
    private long _netPrevRx = -1, _netPrevTx = -1;

    private long _prevIdle, _prevKernel, _prevUser;
    private bool _firstCpuRead = true;
    private NativeMethods.MEMORYSTATUSEX _memStatus;
    private PerformanceCounter? _diskCounter;

    private AuditResult? _lastAuditResult;

    // GPU usage (fix 30): counters persistentes de "GPU Engine" (rebuild periodico por churn de
    // instancias por-proceso). _lastGpuPct = -1 => no disponible / aun sin lectura.
    private readonly List<PerformanceCounter> _gpuCounters = [];
    private int   _gpuRebuildTick = 100; // fuerza (re)build en la primera lectura
    private float _lastGpuPct     = -1f;


    // Procesos (2.4): timer de auto-refresh + guard de lectura concurrente
    private DispatcherTimer? _procTimer;
    private bool             _procTimerRunning  = false;
    private bool             _procRefreshing    = false;
    private bool             _procLoaded        = false;  // carga lazy al entrar a Herramientas
    private const int        ProcTimerIntervalSec = 3;

    // Cache del system info, reusada por varias secciones (Limpieza, TRIM, Reporte HTML ex-3.1)
    private SystemSnapshot?  _systemInfo;

    // Bloatware (4.1): cache de la lista detectada + checks por indice
    private IReadOnlyList<DetectedApp>? _bloatList;
    private readonly Dictionary<int, CheckBox> _bloatChecks = [];
    private bool _bloatLoaded = false;   // carga lazy: escanea al entrar a la tab la 1ra vez

    // Startup manager (4.2): cache de la lista de items de arranque
    private IReadOnlyList<StartupItem>? _startupItems;
    private bool _startupLoaded = false;

    // Historial (4.6): flag de carga lazy
    private bool _historyLoaded = false;

    // Ajustes (BUG 3): flag de carga lazy del calculo de tamano de backups
    private bool _settingsLoaded = false;

    // Toast in-app (BUG 6): timer unico reutilizable que oculta el toast; se
    // reinicia con cada nuevo toast para que no queden colgados.
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    // Onboarding (5.2): evita relanzar el wizard mas de una vez por sesion
    private bool _onboardingChecked = false;

    // Info de componentes (tab Info): cache de la info extendida (WMI) leida una vez
    private ExtendedSystemInfo? _extendedInfo;

    // Prompt 97: textos derivados de datos cacheados (no se recalculan en el tick de 1 s).
    // _homeGpuVramText lo necesita OnMonitorTick para recomponer la linea de la GPU cuando el %
    // no esta disponible; _homeDiskTypeText es el tipo de unidad, que se resuelve una sola vez.
    private string? _homeGpuVramText;
    private string  _homeDiskTypeText = "";

    // Prompt 100: estado del pulso del punto de DNS. _dnsPulseWanted lo fija el estado leido;
    // _dnsPulseRunning es lo que esta corriendo de verdad, para no reiniciar la animacion en cada
    // refresco ni dejarla viva fuera de Home.
    private bool _dnsPulseWanted, _dnsPulseRunning;

    // Estado del Driver Store (seccion Limpieza desde el prompt 75; antes en Herramientas).
    // _tuningLoaded/_tuningSyncing (6.1, los 3 toggles de la ex pestana Tuning Avanzado) se
    // eliminaron en el prompt 56 -- migraron a la seccion Tweaks (ver _tweaksSyncing abajo).
    private IReadOnlyList<DriverPackage> _driverPackages = [];
    private readonly List<CheckBox> _driverChecks = [];
    private bool _driverBackupDone = false;

    // Tweaks (piloto Fase A, 38_fase_a_registro_tweaks_piloto.txt): carga lazy + mismo patron
    // _syncing que Tuning Avanzado (evita que cargar el estado inicial dispare Aplicar/Revertir).
    private bool _tweaksLoaded  = false;
    private bool _tweaksSyncing = false;
    // ResetPanel (prompt 71): panel "Restablecer a default de Windows", != null solo para los 20
    // tweaks "Seguro" (def.RestablecerDefaultAsync != null). UpdateTweakCardUi decide su
    // visibilidad (On + sin Original capturado). null para el resto.
    // Prompt 102: ResetPanel pasa de StackPanel? a FrameworkElement?. La card COMPACTA del tab
    // Tweaks no tiene lugar para el StackPanel de aviso + boton (90 px dentro de una card de
    // 76): usa un boton chico con el aviso en el ToolTip. La card ancha del tab Network sigue
    // usando el StackPanel de siempre. La logica de visibilidad de UpdateTweakCardUi no cambia.
    private readonly Dictionary<string, (Wpf.Ui.Controls.ToggleSwitch Switch, TextBlock Status, FrameworkElement? ResetPanel)> _tweakCardRefs = [];

    // Secciones del tab Tweaks, por categoria: las necesita el chip de la cabecera para
    // llevar el scroll hasta su seccion (BringIntoView).
    private readonly Dictionary<string, FrameworkElement> _tweakSections = [];

    // Contador y barra del encabezado de cada seccion, para refrescarlos sin re-armar la seccion.
    private readonly Dictionary<string, (TextBlock Contador, Grid Barra, Brush Color)> _tweakSectionRefs = [];

    // true mientras corre el barrido inicial del tab, para no recalcular contadores 24 veces.
    private bool _tweaksSweeping;

    // Card "Tweaks activos" del Home (prompt 62, reemplaza a la vieja "Ultima optimizacion" atada a
    // BackupSessionInfo). Cache en memoria SOLO -- no tiene sentido persistirla entre sesiones, es
    // un conteo "ahora mismo". null = todavia no se barrieron los 27 TweakDefinition ni una vez.
    private int? _activeTweaksCount;
    private bool _activeTweaksLoading;
    // Prompt 63: si un Aplicar/Revertir toca cualquier tweak MIENTRAS el barrido inicial todavia
    // esta en vuelo, el numero que ese barrido termine leyendo puede no reflejar ese cambio (el
    // LeerEstadoAsync de ESE tweak especifico pudo haber corrido antes del cambio real) -- y como
    // el mecanismo nunca vuelve a barrer despues del primer calculo (solo incrementa de ahi en
    // mas), ese desfasaje quedaria fijo por el resto de la sesion. AdjustActiveTweaksCache marca
    // esto en true mientras _activeTweaksLoading es true; UpdateActiveTweaksCardAsync lo usa para
    // descartar el resultado del barrido y repetirlo en vez de cachear un numero que ya sabe que
    // esta desactualizado.
    private bool _activeTweaksDirtyDuringSweep;
    // Ultimo TweakState conocido por Id, para poder calcular el delta (+1/-1) cuando un
    // Aplicar/Revertir individual cambia el estado real, sin tener que re-barrer los 27. Se
    // alimenta gratis desde UpdateTweakCardUi (todo render de una card pasa por ahi), tanto en la
    // carga inicial de Tweaks/Network como en cada Aplicar/Revertir.
    private readonly Dictionary<string, TweakState> _lastKnownTweakState = [];

    // Network (Fase C, Paso 1, 47_fase_c_paso1_seccion_network.txt): panel hermano de Tweaks, misma
    // mecanica de carga lazy -- comparte _tweakCardRefs/_tweaksSyncing con Tweaks (dict indexado por
    // Id de tweak, unico en todo el registro, asi que convive sin choques entre los dos paneles).
    private bool _networkLoaded = false;
    // Limpieza (Fase C, Paso 3, 49_fase_c_paso3_seccion_limpieza.txt): sin dictionary de card refs
    // propio -- es UNA sola card con checkboxes + boton, no una lista de N cards generadas.
    private bool _limpiezaLoaded = false;

    private static readonly SolidColorBrush BrushGreen  = FreezeBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly SolidColorBrush BrushYellow = FreezeBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush BrushRed    = FreezeBrush(Color.FromRgb(0xEF, 0x44, 0x44));
    private static readonly SolidColorBrush BrushBlue   = FreezeBrush(Color.FromRgb(0x00, 0xC8, 0xFF));
    private static readonly SolidColorBrush BrushGray   = FreezeBrush(Color.FromRgb(0x55, 0x55, 0x55));

    // Licencias (5.1): gris del estado Free (reusado por varias cards). Los brushes del
    // banner de trial (BrushTrialBg/Bd, BrushExpBg/Bd) se eliminaron con el trial (prompt 82).
    private static readonly SolidColorBrush BrushLicFree = FreezeBrush(Color.FromRgb(0x88, 0x88, 0x88));

    // Tuning (6.1): colores de las filas del Driver Store
    private static readonly SolidColorBrush BrushRowBg     = FreezeBrush(Color.FromRgb(0x11, 0x11, 0x11));
    private static readonly SolidColorBrush BrushDriverName = FreezeBrush(Color.FromRgb(0xDD, 0xDD, 0xDD));
    private static readonly SolidColorBrush BrushDriverDate = FreezeBrush(Color.FromRgb(0x66, 0x66, 0x66));

    // nav buttons indexados por TAB (0-10 tras eliminar la pestaña Consola, fix 27, y la pestaña
    // Tuning Avanzado, prompt 56; navTweaks = 8 desde el piloto Fase A). navConsola NO esta aca:
    // dejo de ser tab y ahora abre el overlay.
    private Button[] _navButtons = [];
    // Subconjunto que usa el estilo de ICONO (fila inferior del sidebar): Ajustes y Licencia.
    // navConsola tambien es icono pero se maneja aparte (no mapea a tab). Fix 27.
    private Button[] _iconNavButtons = [];

    public MainWindow()
    {
        InitializeComponent();

        // Prompt 99: los graficos de fondo se arman una sola vez. Los colores salen de los recursos
        // existentes (AccentColor de App.xaml, BrushFgMuted del tema), no de literales nuevos.
        var accent = (Color)FindResource("AccentColor");
        var neutro = ((SolidColorBrush)FindResource("BrushFgMuted")).Color;
        _chartCpuArea     = new AreaChart(chartCpu, chartCpuFill, chartCpuLine, accent);
        _chartRamArea     = new AreaChart(chartRam, chartRamFill, chartRamLine, accent);
        _chartGpuArea     = new AreaChart(chartGpu, chartGpuFill, chartGpuLine, accent);
        _chartNetDownArea = new AreaChart(chartNet, chartNetDownFill, chartNetDownLine, accent);
        _chartNetUpArea   = new AreaChart(chartNet, chartNetUpFill,   chartNetUpLine,   neutro);

        _memStatus.dwLength = NativeMethods.MemoryStatusExSize;
        Loaded += OnLoaded;
        StateChanged += OnStateChanged;
        // Se re-engancha en varios puntos a proposito -- ver AttachResizeHitTestHook.
        SourceInitialized += (_, _) => AttachResizeHitTestHook();
        ContentRendered   += (_, _) => Dispatcher.BeginInvoke(
            new Action(AttachResizeHitTestHook), DispatcherPriority.ApplicationIdle);
        Activated         += (_, _) => AttachResizeHitTestHook();
    }

    // HwndSource invoca sus hooks del ULTIMO agregado al primero y corta en cuanto uno marca
    // handled, asi que para ganarle al hook de WindowChromeWorker hay que engancharse DESPUES que
    // el. Medido sobre esta ventana: enganchando solo en SourceInitialized -- y tambien solo en
    // Loaded -- el barrido seguia dando HTLEFT/HTTOP/...; el chrome se engancha mas tarde que los
    // dos. Recien re-enganchando despues del primer render (ContentRendered + un post a
    // ApplicationIdle) el barrido pasa a dar HTCLIENT en todo el perimetro.
    // Remove + Add es idempotente y barato, asi que ademas se repite en Activated: si WPF-UI
    // vuelve a aplicar el chrome en algun momento (cambio de tema/backdrop), el nuestro se
    // recoloca ultimo solo, sin depender de haber acertado un unico punto de enganche.
    private void AttachResizeHitTestHook()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource src) return;
        src.RemoveHook(BlockResizeHitTest);
        src.AddHook(BlockResizeHitTest);
    }

    // Prompt 94: el cursor de redimensionar seguia apareciendo en los 4 bordes y las 4 esquinas
    // aunque ResizeMode fuera NoResize y el WindowChrome de FluentWindow tuviera
    // ResizeBorderThickness=0,0,0,0. Causa medida sobre esta ventana viva: FluentWindow deja
    // GlassFrameThickness en 1e-05 (no-default) para conservar el marco DWM, y con eso
    // WindowChromeWorker consulta DwmDefWindowProc ANTES de su propio hit-test; DWM devuelve
    // HTLEFT/HTTOP/HTBOTTOMRIGHT/... por su cuenta, sin mirar el ResizeBorderThickness del chrome.
    // El barrido pixel por pixel dio codigos de resize en los 2 px exteriores de todo el perimetro
    // (offsets -4 a +1 respecto del RECT), y HTCAPTION/HTCLOSE recien a partir del tercer pixel.
    //
    // Por que un hook y no algo declarativo: poner ResizeBorderThickness=0 es exactamente lo que ya
    // habia y no alcanza. Lo unico declarativo que cortaria el mecanismo es GlassFrameThickness=0,
    // que apaga la consulta a DWM pero tambien se lleva el marco/sombra de la ventana -- regresion
    // visual a cambio de nada. El hook es quirurgico: convierte SOLO los 8 codigos de resize en
    // HTCLIENT dentro de esa banda de 2 px y deja pasar todo lo demas (HTCAPTION, que es el arrastre
    // desde la barra de titulo, y HTCLOSE/HTMINBUTTON, que son los botones de la ui:TitleBar).
    private static IntPtr BlockResizeHitTest(
        IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != NativeMethods.WM_NCHITTEST) return IntPtr.Zero;
        if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT r)) return IntPtr.Zero;

        // lParam trae el punto en coordenadas de pantalla: x en la palabra baja, y en la alta.
        // Van con signo (monitores a la izquierda/arriba del primario dan negativos).
        long lp = lParam.ToInt64();
        int  x  = unchecked((short)(lp & 0xFFFF));
        int  y  = unchecked((short)((lp >> 16) & 0xFFFF));

        const int band = NativeMethods.ResizeHitTestBand;
        bool enBorde = x < r.Left + band || x >= r.Right  - band
                    || y < r.Top  + band || y >= r.Bottom - band;
        if (!enBorde) return IntPtr.Zero;

        handled = true;
        return new IntPtr(NativeMethods.HTCLIENT);
    }

    // Ventana de tamano fijo: ResizeMode=NoResize (prompt 92; era CanMinimize, que dejaba el
    // WindowChrome de FluentWindow con ResizeBorderThickness=4 y la ventana estirable de cualquier
    // borde -- ver el comentario de la ui:TitleBar en el XAML) tapa los caminos de usuario (borde
    // arrastrable, Win+flecha arriba, snap al borde superior, Maximizar del menu de sistema y del
    // click derecho en la taskbar), y la TitleBar va con ShowMaximize/CanMaximize en False. Lo que
    // NINGUNO de esos tapa es el maximizado por codigo. Este guard es el cierre final: si algo la
    // maximiza, vuelve a Normal. Solo mira Maximized, asi que no interfiere con minimizar.
    // Verificado en runtime contra esta ventana (prompt 93): con un WM_SYSCOMMAND SC_MAXIMIZE
    // externo la ventana queda en 1200x720 y IsZoomed=false -- el guard hace su trabajo.
    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Indexado por TAB (0-9). Consola abre overlay (fuera del array). Fix 30: el tab index de
        // Home (ex Info del sistema) -> navHome ocupa esa posicion; navInfo se elimino.
        // Prompt 56: navTuning se elimino (pestana Tuning Avanzado retirada, migrada a Tweaks) --
        // Tweaks/Network/Limpieza corrieron un indice hacia abajo (9/10/11 -> 8/9/10).
        // Prompt 66: navOptimizar se elimino (tab Optimizar clasico retirado) -- TODOS los indices
        // corrieron un lugar hacia abajo (era 0-10 con Optimizar=0/Home=2, ahora 0-9 con Home=1).
        // Prompt 78: el sidebar se reordeno VISUALMENTE (Tweaks/Network/Limpieza pasaron a PRINCIPAL,
        // Herramientas a SISTEMA, se sacaron los headers de segmento) -- este array y el orden de las
        // TabItem NO cambiaron, solo el orden de los <Button> en el StackPanel del sidebar.
        _navButtons =
        [
            navHerramientas, // 0  (era 1)
            navHome,         // 1  (era navInfo; el tab index ahora es Home; era 2)
            navArranque,     // 2  (era 3)
            navBloatware,    // 3  (era 4)
            navHistorial,    // 4  (era 5)
            navAjustes,      // 5  — icono (era 6)
            navLicencia,     // 6  — icono (era 7)
            navTweaks,       // 7  — piloto Fase A (era 8)
            navNetwork,      // 8  — Fase C, Paso 1 (era 9)
            navLimpieza,     // 9  — Fase C, Paso 3 (era 10)
        ];
        _iconNavButtons = [navAjustes, navLicencia];

        navHerramientas.Click += (_, _) => SetActiveNav(0);   // era 1, prompt 66 (retiro tab Optimizar)
        navHome.Click         += (_, _) => SetActiveNav(1);   // Home (ex Info, fix 30; era 2)
        navArranque.Click     += (_, _) => SetActiveNav(2);   // era 3
        navBloatware.Click    += (_, _) => SetActiveNav(3);   // era 4
        navHistorial.Click    += (_, _) => SetActiveNav(4);   // era 5
        navAjustes.Click      += (_, _) => SetActiveNav(5);   // era 6
        navLicencia.Click     += (_, _) => SetActiveNav(6);   // era 7
        navTweaks.Click       += (_, _) => SetActiveNav(7);   // Tweaks (era 8, prompt 56 lo dejo en 8; era 9)
        navNetwork.Click      += (_, _) => SetActiveNav(8);   // Network, Fase C Paso 1 (era 9)
        navLimpieza.Click     += (_, _) => SetActiveNav(9);   // Limpieza, Fase C Paso 3 (era 10)
        // Consola: el icono ABRE EL OVERLAY en modo consulta (no navega a ninguna tab).
        navConsola.Click      += (_, _) => OpenConsoleOverlay(running: false);

        // Network / DNS (Fase C, Paso 2, 48_fase_c_paso2_dns_dnsflush.txt): card propia, no
        // generada por BuildTweakCard -- Aplicar/Restaurar son dos botones separados, no un toggle.
        btnNetDnsApply.Click += async (_, _) =>
        {
            btnNetDnsApply.IsEnabled = false;
            try
            {
                var provider = OptimizationService.DnsProviders[cboNetDnsProvider.SelectedIndex];
                await DnsPresetService.ApplyAsync(provider);
                await RefreshDnsCardAsync();
            }
            catch (Exception ex)
            {
                lblNetDnsStatus.Text       = $"Error al aplicar: {ex.Message}";
                lblNetDnsStatus.Foreground = BrushRed;
            }
            finally { btnNetDnsApply.IsEnabled = true; }
        };
        btnNetDnsRestore.Click += async (_, _) =>
        {
            btnNetDnsRestore.IsEnabled = false;
            try
            {
                await DnsPresetService.RestoreAsync();
                await RefreshDnsCardAsync(); // recalcula IsEnabled segun HasOriginalCaptured()
            }
            catch (Exception ex)
            {
                lblNetDnsStatus.Text       = $"Error al restaurar: {ex.Message}";
                lblNetDnsStatus.Foreground = BrushRed;
                btnNetDnsRestore.IsEnabled = true;
            }
        };

        // Limpieza (Fase C, Paso 3, 49_fase_c_paso3_seccion_limpieza.txt): dialogo de confirmacion
        // (mismo ConfirmOptimizationDialog del tab Optimizar clasico) + OptimizationService.
        // CleanupTweaks (subida a internal para reusarla sin duplicar las 8 rutinas de borrado).
        btnRunLimpieza.Click += async (_, _) => await RunLimpiezaAsync();

        // TRIM/Desfrag (Fase C, Paso 4, tab Herramientas): App.Worker.RunAsync + OpenConsoleOverlay,
        // el mismo mecanismo ya usado por la optimizacion completa y por Desinstalar bloatware --
        // "Detener" del overlay ya cancela via App.Worker.Cancel() de forma generica, sin cablear
        // un boton propio.
        btnRunTrim.Click += async (_, _) => await RunTrimAsync();

        // Home (fix 30): botones de bienvenida + bloques de la columna derecha (prompt 97).
        btnHomeSysInfo.Click     += (_, _) => OpenSystemInfoOverlay();
        // Prompt 97: "Optimizar ahora" (btnHomeOptimize) y "Ver tweaks" (btnHomeViewTweaks) se
        // eliminaron del XAML -- los dos navegaban a Tweaks y quedaron cubiertos por el bloque
        // clickeable de la columna derecha. Cada bloque navega con el MISMO SetActiveNav que usa
        // el sidebar, no con un mecanismo propio.
        cardHomeTweaks.MouseLeftButtonUp += (_, _) => SetActiveNav(7); // Tweaks
        cardHomeRed.MouseLeftButtonUp    += (_, _) => SetActiveNav(8); // Network
        cardHomeDisco.MouseLeftButtonUp  += (_, _) => SetActiveNav(9); // Limpieza

        // Prompt 102: los chips de la cabecera del tab Tweaks NAVEGAN a su seccion (no filtran).
        // La cabecera esta fuera del ScrollViewer, asi que despues de saltar los tres chips siguen
        // visibles. BringIntoView sobre el Border de la seccion es lo que mueve el scroll.
        chipTwkRend.MouseLeftButtonUp     += (_, _) => ScrollToTweakSection(TweakCategoria.Rendimiento);
        chipTwkPriv.MouseLeftButtonUp     += (_, _) => ScrollToTweakSection(TweakCategoria.Privacidad);
        chipTwkSegPlano.MouseLeftButtonUp += (_, _) => ScrollToTweakSection(TweakCategoria.SegundoPlano);

        // Prompt 106: acciones en masa. Las tres pasan SIEMPRE por su dialogo de confirmacion
        // (RunTweaksBulk*Async no ejecuta nada antes de que ShowDialog devuelva true).
        btnTwkApplyRecom.Click += async (_, _) => await RunTweaksBulkApplyAsync(soloRecomendados: true);
        btnTwkApplyAll.Click   += async (_, _) => await RunTweaksBulkApplyAsync(soloRecomendados: false);
        btnTwkResetAll.Click   += async (_, _) => await RunTweaksBulkResetAsync();
        // Fase C, Paso 5: QuickActionDefinition "RestorePoint" -- resultado via ShowToast, mismo
        // mecanismo que ya usa Home para el resumen post-optimizacion (no una card dedicada).
        btnHomeRestorePoint.Click += async (_, _) =>
        {
            btnHomeRestorePoint.IsEnabled = false;
            try
            {
                var action = App.QuickActions.Find("RestorePoint");
                if (action is not null) ShowToast(await action.EjecutarAsync());
            }
            catch (Exception ex) { ShowToast($"Error: {ex.Message}"); }
            finally { btnHomeRestorePoint.IsEnabled = true; }
        };
        // Ficha de detalle del tab Tweaks (prompt 104): cerrable con el boton o clickeando el
        // scrim. Mismo mecanismo que el overlay de System Info; el scrim solo cubre el tab, asi
        // que el sidebar sigue navegable con la ficha abierta.
        btnTwkDetClose.Click += (_, _) => CloseTweakDetail();
        tweakDetailOverlay.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == tweakDetailOverlay) CloseTweakDetail();
        };
        // El toggle de la ficha llama a los MISMOS ApplyTweakAsync/RevertTweakAsync que el de la
        // card -- no hay un segundo camino de aplicacion. La card de atras se sincroniza sola
        // porque los dos pasan por UpdateTweakCardUi, y la ficha tambien (ver el enganche al final
        // de ese metodo). El guard _tweaksSyncing es el mismo que ya protege al de la card.
        tglTwkDet.Checked   += async (_, _) => { if (!_tweaksSyncing && _tweakDetailDef is { } d) await ApplyTweakAsync(d); };
        tglTwkDet.Unchecked += async (_, _) => { if (!_tweaksSyncing && _tweakDetailDef is { } d) await RevertTweakAsync(d); };
        btnTwkDetReset.Click += async (_, _) => { if (_tweakDetailDef is { } d) await ResetTweakToDefaultAsync(d); };

        // System Info overlay: siempre cerrable (no hay operacion que proteger).
        btnSysInfoClose.Click += (_, _) => CloseSystemInfoOverlay();
        systemInfoOverlay.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == systemInfoOverlay) CloseSystemInfoOverlay();
        };

        App.Settings.Load();
        App.Settings.Apply(this);

        App.Logger   = new AppLogger(rtbLog, logScroll, btnErrBadge, lblErrCount);
        // Progreso SOLO en el overlay de consola (fix 28.3): la barra de Optimizar se removio,
        // asi que ProgressService apunta directo a los controles del overlay.
        App.Progress = new ProgressService(progressBarConsole, lblProgressConsole, lblPctConsole);

        // Badge de errores -> abre el OVERLAY en modo consulta Y limpia el cartel visible (fix 28.4):
        // ClearErrorBadge oculta el badge y resetea el conteo visible SIN borrar los errores del log.
        btnErrBadge.Click += (_, _) => { App.Logger.ClearErrorBadge(); OpenConsoleOverlay(running: false); };
        // Overlay de consola (fix 27): "Detener" cancela la operacion en curso via el CTS
        // compartido de App.Worker (mismo path que btnCancelOpt); "Cerrar" cierra el modal.
        btnConsoleStop.Click  += (_, _) => App.Worker.Cancel();
        btnConsoleClose.Click += (_, _) => CloseConsoleOverlay();
        // Cierre modal condicional (fix 28.6): click en el SCRIM (fuera del panel) cierra el overlay
        // SOLO si no hay operacion corriendo. e.OriginalSource == consoleOverlay identifica el click
        // en el area del scrim (no en el panel ni sus hijos). Mientras corre una operacion, no cierra.
        consoleOverlay.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == consoleOverlay && !_consoleOperationRunning)
                CloseConsoleOverlay();
        };
        // Consola: limpiar el log visible (mirror del btnClearLog del PS1)
        btnClearLog.Click += (_, _) =>
        {
            rtbLog.Document.Blocks.Clear();
            lblLogStatus.Text = "Log limpiado";
        };
        // Consola: exportar el log a .txt (mirror del btnExportLog del PS1)
        btnExportLog.Click += (_, _) => ExportConsoleLog();

        try { _diskCounter = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total"); }
        catch { }

        _monitorTimer.Tick += OnMonitorTick;
        _monitorTimer.Start();

        mainTabs.SelectionChanged += OnMainTabsSelectionChanged;
        // Reestructuracion 25: el scoreWidget (SALUD) se saco del header y quedo parkeado
        // colapsado; su deep-link (click -> Info) se remueve por ser inalcanzable. La SALUD
        // visible/navegable vive ahora en Info Sistema.
        btnRecalcScore.Click += async (_, _) => await RecalcScoreAsync();

        // Procesos (2.4)
        btnRefreshProcs.Click     += async (_, _) => await RefreshProcessListAsync();
        btnToggleProcTimer.Click  += (_, _) => ToggleProcTimer();
        chkShowSysProcs.Click     += async (_, _) => await RefreshProcessListAsync();

        // Dispositivos con problemas (2.5)
        btnScanDevices.Click    += async (_, _) => await ScanDevicesAsync();
        btnOpenDevMgmt.Click    += (_, _) =>
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("devmgmt.msc") { UseShellExecute = true });

        // Bloatware (4.1)
        btnScanBloat.Click    += async (_, _) => await ScanBloatwareAsync();
        btnRemoveBloat.Click  += async (_, _) => await InvokeRemoveBloatAsync();
        btnBloatSelAll.Click  += (_, _) => BloatSelectSafe();
        btnBloatSelNone.Click += (_, _) => BloatSelectNone();
        cboBloatFilter.SelectionChanged += OnBloatFilterChanged;

        // Startup manager (4.2)
        btnRefreshStartup.Click += async (_, _) => await RefreshStartupAsync();

        // Mantenimiento automatico (4.3) -- prompt 75: la seccion vive ahora en Limpieza (el
        // cableado no cambia, los controles son los mismos x:Name movidos en el arbol XAML).
        for (int h = 0; h <= 23; h++)
            cboMaintHour.Items.Add(new ComboBoxItem { Content = $"{h:D2}:00" });
        cboMaintHour.SelectedIndex = 10;
        cboMaintFreq.SelectionChanged += (_, _) =>
            cboMaintHour.IsEnabled = cboMaintFreq.SelectedIndex != 2;
        tglMaintenance.Click   += async (_, _) => await ToggleMaintenanceAsync();
        btnRunMaintNow.Click   += async (_, _) => await RunMaintenanceNowAsync();
        _ = UpdateMaintUIAsync();

        // Liberador de RAM (4.5) — los labels RAM los mantiene el monitor (1s);
        // solo cableamos el boton de purga.
        btnFreeRAM.Click += async (_, _) => await FreeRamAsync();

        // Historial + score history (4.6)
        btnRefreshHistory.Click   += async (_, _) => await RefreshHistoryAsync();
        btnOpenBackupFolder.Click += (_, _) => OpenBackupFolder();
        btnRevertLast.Click       += async (_, _) => await RevertLastSessionAsync();

        // Reporte HTML (4.7) -- prompt 66: sin fuente de datos tras retirar el tab Optimizar
        // clasico (ExportHtmlReportAsync dependia de _lastReportActions/_lastFreedMb/_scoreBefore,
        // solo poblados por ese flujo). btnExportHTML se oculta en el XAML del overlay de Consola
        // (Visibility="Collapsed") en vez de exportar datos vacios para siempre; sin caller,
        // ExportHtmlReportAsync se elimino del code-behind.

        // Licencias (5.1, modulo 12C). El banner de trial de Home y su boton "Activar Pro"
        // (btnTrialUpgrade) se eliminaron en el prompt 82 junto con el trial; la pestaña
        // Licencia sigue accesible desde el icono navLicencia del sidebar.
        btnCopyHWID.Click        += (_, _) => CopyHardwareId();
        btnActivateLicense.Click += (_, _) => ActivateLicense();
        btnGetLicense.Click      += (_, _) => GetLicense();
        _ = InitLicenseAsync();

        // Auto-updater (5.3, modulo 14)
        Title             = $"WinBoost v{App.Version}";
        lblVersion.Text   = $"v{App.Version}";
        lblVersionAbout.Text = $"v{App.Version}";
        badgeUpdate.MouseLeftButtonUp += (_, _) => OnUpdateBadgeClick();
        btnCheckUpdatesSettings.Click += async (_, _) => await CheckForUpdatesAsync(manual: true);
        _ = CheckForUpdatesAsync(manual: false);

        // Limpieza del Driver Store -- prompt 75: la seccion se movio de Herramientas a Limpieza
        // (el cableado y los handlers no cambian; TuningService sigue siendo el servicio). Los 3
        // ui:ToggleSwitch 16B de la ex pestana Tuning Avanzado migraron a Tweaks en el prompt 56.
        btnScanDrvStore.Click += async (_, _) => await ScanObsoleteDriversAsync();
        btnDriverBackup.Click += async (_, _) => await ExportDriverBackupAsync();
        btnDriverDelete.Click += async (_, _) => await DeleteSelectedDriversAsync();

        // Ajustes: tema + seccion de mantenimiento/backup (BUG 3 y 4)
        WireSettingsControls();

        // Toast in-app (BUG 6): al vencer el timer, oculta el toast
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); toastHost.Visibility = Visibility.Collapsed; };

        SetActiveNav(1); // Home = entrada de la app (fix 30; era 2, prompt 66)
        App.Logger.Log("WinBoost iniciado", "head");

        _ = LoadSystemInfoAsync();
    }

    // ── Toast in-app (BUG 6, mirror de Show-ToastNotification) ────────────────
    // Muestra el toast y (re)arranca el timer de auto-hide. Si aparece otro toast
    // antes de que venza, el Stop()+Start() reinicia la cuenta: no quedan colgados.
    private void ShowToast(string message)
    {
        void Run()
        {
            toastText.Text        = message;
            toastHost.Visibility  = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }
        if (Dispatcher.CheckAccess()) Run();
        else Dispatcher.BeginInvoke(Run);
    }

    // ── Ajustes: tema + mantenimiento/backup (BUG 3 y 4) ──────────────────────
    // El tab Ajustes en C# habia quedado sin cablear: el combo de tema no hacia
    // nada, la ruta de backups estaba vacia y el tamano se colgaba en "Calculando...".
    private void WireSettingsControls()
    {
        // --- Tema: dark-only, selector fijo en "Oscuro" y deshabilitado (XAML) ---
        // WinBoost no tiene rama light/auto (decision de producto, ver CHANGELOG.md);
        // sin handler porque el combo no puede disparar cambios (IsEnabled="False").

        // --- Ruta de sesiones de backup (BUG 3) ---
        lblBackupPath.Text = App.Settings.Current.BackupRoot;

        // --- Retencion de backups (BUG 3) ---
        cboBackupRetention.SelectedIndex = App.Settings.Current.BackupRetainDays switch
        {
            7  => 0,
            14 => 1,
            30 => 2,
            60 => 3,
            0  => 4,   // Ilimitado
            _  => 2,
        };
        cboBackupRetention.SelectionChanged += (_, _) =>
        {
            App.Settings.Current.BackupRetainDays = cboBackupRetention.SelectedIndex switch
            {
                0 => 7,
                1 => 14,
                2 => 30,
                3 => 60,
                4 => 0,   // Ilimitado
                _ => 30,
            };
            App.Settings.Save();
        };

        // --- Abrir carpeta de backups (BUG 3) ---
        btnOpenBackups.Click += (_, _) => OpenBackupRootFolder();

        // --- Cambiar ruta de backups ---
        btnChangeBackupPath.Click += (_, _) =>
        {
            try
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Elegir carpeta de backups",
                    InitialDirectory = Directory.Exists(App.Settings.Current.BackupRoot)
                        ? App.Settings.Current.BackupRoot
                        : AppSettings.DefaultBackupRoot,
                };
                if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
                {
                    App.Settings.Current.BackupRoot = dlg.FolderName;
                    App.Settings.Save();
                    lblBackupPath.Text = dlg.FolderName;
                    _settingsLoaded = false;   // recalcular tamano con la nueva ruta
                    _ = LoadBackupInfoAsync();
                }
            }
            catch (Exception ex) { App.Logger.Log($"No se pudo cambiar la ruta de backups: {ex.Message}", "err"); }
        };
    }

    // Abre la carpeta raiz de backups en el Explorador (creandola si no existe).
    private void OpenBackupRootFolder()
    {
        try
        {
            string root = App.Settings.Current.BackupRoot;
            Directory.CreateDirectory(root);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(root)
            { UseShellExecute = true });
        }
        catch (Exception ex) { App.Logger.Log($"No se pudo abrir la carpeta de backups: {ex.Message}", "err"); }
    }

    // Calcula tamano + conteo de sesiones de la carpeta de backups fuera del hilo UI
    // (BUG 3: antes se quedaba en "Calculando..." porque nunca se disparaba el calculo).
    private async Task LoadBackupInfoAsync()
    {
        if (_settingsLoaded) return;
        _settingsLoaded = true;

        lblBackupPath.Text   = App.Settings.Current.BackupRoot;
        lblBackupCount.Text  = "Calculando...";
        string root = App.Settings.Current.BackupRoot;

        var (count, mb) = await Task.Run(() =>
        {
            int sessions = 0; double sizeMb = 0;
            try
            {
                if (Directory.Exists(root))
                {
                    sessions = Directory.EnumerateDirectories(root).Count();
                    long bytes = 0;
                    foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    {
                        try { bytes += new FileInfo(f).Length; } catch { }
                    }
                    sizeMb = bytes / (1024.0 * 1024.0);
                }
            }
            catch { }
            return (sessions, Math.Round(sizeMb, 1));
        });

        lblBackupCount.Text = count == 0
            ? "Sin sesiones de backup guardadas"
            : $"{count} sesion(es) · {mb} MB";
    }

    private void SetActiveNav(int index)
    {
        mainTabs.SelectedIndex = index;

        var txtActive   = (Style)FindResource("BtnNavActive");
        var txtInactive = (Style)FindResource("BtnNav");
        var icoActive   = (Style)FindResource("BtnNavIconActive");
        var icoInactive = (Style)FindResource("BtnNavIcon");

        // Cada boton usa el estilo segun sea item de texto o icono (fila inferior, fix 27):
        // aplicar el estilo de texto a un boton-icono lo rompe visualmente, y viceversa.
        for (int i = 0; i < _navButtons.Length; i++)
        {
            bool active = i == index;
            bool isIcon = Array.IndexOf(_iconNavButtons, _navButtons[i]) >= 0;
            _navButtons[i].Style = isIcon
                ? (active ? icoActive : icoInactive)
                : (active ? txtActive : txtInactive);
        }
        // navConsola (icono, fuera del array) nunca queda activo por tab: pill solo en hover o
        // mientras el overlay esta abierto (eso lo maneja OpenConsoleOverlay/CloseConsoleOverlay).
        if (consoleOverlay.Visibility != Visibility.Visible)
            navConsola.Style = icoInactive;

        // animacion de opacidad 0->1 sobre el contenido de la tab activa
        try
        {
            if (mainTabs.SelectedContent is UIElement content)
            {
                content.Opacity = 0;
                content.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
            }
        }
        catch { }
    }

    // ── Consola overlay (fix 27) ─────────────────────────────────────────────
    // La consola dejo de ser pestaña: ahora es un overlay MODAL. Se abre en modo OPERACION
    // (running:true) cuando arranca una tarea con output (optimizacion, bloatware) — muestra
    // "Detener" y bloquea "Cerrar" hasta terminar/cancelar; o en modo CONSULTA (running:false)
    // desde el icono navConsola o el badge de errores — sin "Detener", "Cerrar" habilitado,
    // mostrando el log acumulado de la sesion (el rtbLog nunca se limpio solo).
    // _consoleOperationRunning gobierna el cierre modal condicional (fix 28.6): mientras es true,
    // ni el click en el scrim ni "Cerrar" cierran el overlay (solo "Detener" o terminar).
    private bool _consoleOperationRunning;

    private void OpenConsoleOverlay(bool running)
    {
        _consoleOperationRunning = running;
        consoleOverlay.Visibility = Visibility.Visible;
        navConsola.Style = (Style)FindResource("BtnNavIconActive"); // pill mientras esta abierto

        if (running)
        {
            btnConsoleStop.Visibility = Visibility.Visible;
            btnConsoleStop.IsEnabled  = true;
            btnConsoleClose.IsEnabled = false;      // no se cierra el modal hasta terminar/cancelar
            SetConsoleChip("Ejecutando", BrushGreen);
        }
        else
        {
            btnConsoleStop.Visibility = Visibility.Collapsed;
            btnConsoleClose.IsEnabled = true;
            SetConsoleChip("Consulta", BrushGray);
        }

        // Mostrar lo ultimo del log al abrir (tras el layout del overlay recien visible).
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => logScroll.ScrollToEnd()));
    }

    // Llamar al terminar (o cancelar) la operacion: oculta "Detener" y habilita "Cerrar".
    private void ConsoleOperationCompleted()
    {
        _consoleOperationRunning = false; // ya se puede cerrar (Cerrar y click-afuera habilitados)
        btnConsoleStop.Visibility = Visibility.Collapsed;
        btnConsoleClose.IsEnabled = true;
        SetConsoleChip("Completado", BrushGreen);
    }

    private void CloseConsoleOverlay()
    {
        // Guard: mientras corre una operacion no se cierra (fix 28.6). El scrim ya lo chequea, pero
        // esto blinda cualquier otra via (p.ej. si "Cerrar" quedara habilitado por error).
        if (_consoleOperationRunning) return;

        consoleOverlay.Visibility = Visibility.Collapsed;
        navConsola.Style = (Style)FindResource("BtnNavIcon");

        // Reset de la barra y el estado al cerrar (fix 28.5): la proxima apertura arranca limpia.
        progressBarConsole.Value = 0;
        lblProgressConsole.Text  = "Listo";
        lblPctConsole.Text       = "";
        SetConsoleChip("En espera...", BrushGray);
    }

    private void SetConsoleChip(string text, SolidColorBrush brush)
    {
        lblLogStatus.Text       = text;
        lblLogStatus.Foreground = brush;
    }

    // ── Monitor async ────────────────────────────────────────────────────────

    // Fix 30: el monitor ahora alimenta los MEDIDORES CIRCULARES del Home (CPU/RAM/GPU) en vez de
    // las barras verticales de Info del sistema (eliminada). Sigue manteniendo los labels TOTAL/EN
    // USO/LIBRE del "Liberador de RAM" (Herramientas). Se dejaron de mostrar (junto con Info) la
    // actividad de disco, el % de C: y las temperaturas CPU/GPU.
    private async void OnMonitorTick(object? sender, EventArgs e)
    {
        var data = await Task.Run(ReadMetrics);

        SetGaugeArc(arcCpu, segCpu, lblGaugeCpu, data.CpuPct, available: true, track: trackCpu);

        double ramPct = data.RamTotalGb > 0 ? data.RamUsedGb / data.RamTotalGb * 100.0 : 0;
        SetGaugeArc(arcRam, segRam, lblGaugeRam, ramPct, available: true, track: trackRam);

        // GPU: best-effort (Windows no lo expone tan limpio como CPU/RAM). -1 = no disponible.
        bool gpuOk = data.GpuPct >= 0;
        SetGaugeArc(arcGpu, segGpu, lblGaugeGpu, data.GpuPct, available: gpuOk, track: trackGpu);

        // Prompt 97: estado vacio EXPLICITO de la GPU. El % es el dato mas fragil de los cuatro
        // (depende de la categoria de contadores "GPU Engine", que no existe en todas las
        // instalaciones). En vez de un guion suelto, la linea de detalle dice por que no hay dato;
        // el modelo y la VRAM de la card se siguen mostrando igual, poblados desde
        // PopulateSystemInfoControls/PopulateHomeHardwareAsync.
        if (!gpuOk && _homeGpuVramText is { } vram)
            lblHomeGpuDetail.Text = $"{vram} - uso no disponible en este equipo";
        // Prompt 100: la aclaracion "% de uso" se oculta cuando NO hay porcentaje que aclarar --
        // si no, contradiria el "N/D" del donut. Al vivir en la fila horizontal del titulo, ocultarla
        // no mueve nada del layout.
        lblHomeGpuUnit.Visibility = gpuOk ? Visibility.Visible : Visibility.Collapsed;

        // Prompt 98: la card de DISCO de la franja de monitoreo se retiro (duplicaba este mismo
        // dato). Los elementos visuales de esa card y su SetGaugeArc se fueron con ella; la
        // LECTURA no se toco -- SysDiskFreeGb/SysDiskTotalGb los sigue calculando ReadMetrics con
        // el mismo DriveInfo de siempre y ahora alimentan solo el bloque "DISCO DEL SISTEMA" de la
        // columna derecha.
        if (data.SysDiskTotalGb > 0)
        {
            lblHomeDiscoValue.Text  = $"{data.SysDiskFreeGb:F0} GB libres";
            lblHomeDiscoDetail.Text = $"de {data.SysDiskTotalGb:F0} GB en total. {_homeDiskTypeText}";

            // Prompt 100: SysDiskUsagePct habia quedado huerfano al retirarse la card de DISCO del
            // monitoreo (prompt 98). Ahora alimenta la barra de ocupacion, sin calculo nuevo.
            double usado = Math.Clamp(data.SysDiskUsagePct, 0, 100);
            colHomeDiscoUsed.Width = new GridLength(usado, GridUnitType.Star);
            colHomeDiscoFree.Width = new GridLength(100 - usado, GridUnitType.Star);
            lblHomeDiscoPct.Text   = $"{usado:F0}% usado";

            // Umbrales pensados para un disco de SISTEMA, donde Windows necesita margen libre para
            // archivo de paginacion, actualizaciones y puntos de restauracion: por debajo de 80%
            // es uso normal; 80-89% ya conviene mirarlo; 90% o mas es critico.
            barHomeDiscoUsed.Background = usado >= 90 ? BrushRed
                                        : usado >= 80 ? BrushYellow
                                        : BrushBlue;
        }

        // Labels del "Liberador de RAM" (Herramientas): los mantiene el monitor cada segundo.
        lblRAMTotal.Text = $"{data.RamTotalGb:F0} GB";
        lblRAMUsed.Text  = $"{data.RamUsedGb:F1} GB";
        lblRAMFree.Text  = $"{(data.RamTotalGb - data.RamUsedGb):F1} GB";
        lblHomeRamDetail.Text = $"{data.RamUsedGb:F1} GB en uso de {data.RamTotalGb:F0} GB";

        // ── Prompt 99: historial + graficos de fondo ──────────────────────────────────────────
        // Se alimenta con los MISMOS valores que ya se calcularon arriba: ninguna lectura nueva.
        _histCpu.Add(data.CpuPct);
        _histRam.Add(ramPct);
        _chartCpuArea.Draw(_histCpu, 100);   // escala FIJA 0-100: es un porcentaje, auto-escalarlo
        _chartRamArea.Draw(_histRam, 100);   // haria que un 3% de uso se viera como un pico enorme

        // GPU: un -1 (metrica no disponible) NO entra al buffer como cero. Sin dato, la card no
        // dibuja grafico y conserva el estado vacio que definio el corte 97.
        if (gpuOk) { _histGpu.Add(data.GpuPct); _chartGpuArea.Draw(_histGpu, 100); }
        else       { _chartGpuArea.Clear(); }

        UpdateNetCard(data);
    }

    // Prompt 99: card de RED. El grafico auto-escala al maximo de la ventana visible pero contra
    // un piso (NetScaleFloorBytes), y las dos series comparten esa escala para que se puedan
    // comparar entre si.
    private void UpdateNetCard(Metrics data)
    {
        if (data.NetAdapters == 0)
        {
            rowHomeNetSpeeds.Visibility = Visibility.Collapsed;
            lblHomeNetNote.Visibility   = Visibility.Visible;
            _histNetDown.Clear();
            _histNetUp.Clear();
            _chartNetDownArea.Clear();
            _chartNetUpArea.Clear();
            return;
        }

        rowHomeNetSpeeds.Visibility = Visibility.Visible;
        lblHomeNetNote.Visibility   = Visibility.Collapsed;

        // NetRxBps < 0 = tick sin delta valido (el primero, o un contador reseteado): no se
        // inventa un valor ni se mete un cero en el buffer; se deja lo que ya habia dibujado.
        if (data.NetRxBps >= 0)
        {
            _histNetDown.Add(data.NetRxBps);
            _histNetUp.Add(data.NetTxBps);
            lblHomeNetDown.Text = FormatBps(data.NetRxBps);
            lblHomeNetUp.Text   = FormatBps(data.NetTxBps);
        }

        double max = Math.Max(NetScaleFloorBytes,
                              Math.Max(_histNetDown.Max(), _histNetUp.Max()));
        // Recepcion primero (magnitud tipica mayor) y envio encima, para que la serie chica no
        // quede tapada por la grande.
        _chartNetDownArea.Draw(_histNetDown, max);
        _chartNetUpArea.Draw(_histNetUp, max);
    }

    // Kbps / Mbps segun magnitud. Los contadores vienen en bytes; se pasan a bits para que la
    // unidad sea la que el usuario espera al hablar de velocidad de conexion.
    private static string FormatBps(double bytesPerSec)
    {
        double bits = bytesPerSec * 8;
        return bits >= 1_000_000 ? $"{bits / 1_000_000:F1} Mbps" : $"{bits / 1_000:F0} Kbps";
    }

    // Medidor circular CUSTOM del Home (fix 31): ui:ProgressRing es un spinner indeterminado, no
    // sirve como gauge. Aca dibujamos el arco de progreso mutando el ArcSegment del Path: el track
    // gris (Ellipse) y el StartPoint (arriba, 12 en punto) son fijos en XAML; solo cambian el punto
    // final del arco, IsLargeArc, y el color por umbral.
    // Prompt 97: pasa a instancia (para leer los pinceles del tema con FindResource, sin duplicar
    // colores en codigo) y recibe el Ellipse del track, para poder atenuarlo en el estado vacio.
    private void SetGaugeArc(System.Windows.Shapes.Path arc, ArcSegment seg, TextBlock lbl,
                             double pct, bool available, System.Windows.Shapes.Ellipse? track = null)
    {
        if (!available)
        {
            // Estado vacio deliberado: donut apagado (track al tono de control, mas oscuro que el
            // borde normal) y "N/D" en gris, en vez de un "--" que se lee como un bug.
            arc.Visibility = Visibility.Collapsed;
            lbl.Text       = "N/D";
            lbl.Foreground = BrushGray;
            if (track is not null) track.Stroke = (Brush)FindResource("BrushCtrl");
            return;
        }

        lbl.Foreground = (Brush)FindResource("BrushFg1");
        if (track is not null) track.Stroke = (Brush)FindResource("BrushBorder");

        double v = Math.Clamp(pct, 0, 100);
        lbl.Text = $"{v:F0}%";

        if (v < 0.5) { arc.Visibility = Visibility.Collapsed; return; } // 0%: sin arco
        arc.Visibility = Visibility.Visible;
        arc.Stroke = v > 85 ? BrushRed : v > 60 ? BrushYellow : BrushBlue; // color por carga

        // Geometria del XAML (prompt 97: el donut bajo de 96 a 90 para achicar la franja de
        // monitoreo): Ellipse 90 con StrokeThickness 8 -> radio (90-8)/2 = 41, centro 45.
        const double cx = 45, cy = 45, r = 41;
        double sweep    = Math.Min(359.9, v / 100.0 * 360.0);
        double endAngle = (-90.0 + sweep) * Math.PI / 180.0; // arranca arriba (-90), horario
        seg.Point      = new System.Windows.Point(cx + r * Math.Cos(endAngle), cy + r * Math.Sin(endAngle));
        seg.IsLargeArc = sweep > 180.0;
    }

    private Metrics ReadMetrics()
    {
        float cpu = ReadCpuPct();

        _memStatus.dwLength = NativeMethods.MemoryStatusExSize;
        NativeMethods.GlobalMemoryStatusEx(ref _memStatus);
        double totalGb = _memStatus.ullTotalPhys / 1_073_741_824.0;
        double usedGb  = (_memStatus.ullTotalPhys - _memStatus.ullAvailPhys) / 1_073_741_824.0;

        double diskPct = 0;
        try { diskPct = Math.Clamp(_diskCounter?.NextValue() ?? 0f, 0f, 100f); }
        catch { }

        // % usado del disco del sistema (C:). Casi estatico, pero DriveInfo es
        // instantaneo y aca corremos fuera del hilo UI (Task.Run), sin costo.
        // Prompt 97: el mismo DriveInfo que ya se consultaba para el porcentaje ahora tambien
        // devuelve libre/total en GB, que alimentan la card DISCO del monitoreo y el bloque DISCO
        // de la columna derecha. Es la MISMA consulta, no una nueva.
        double sysUsagePct = 0, sysFreeGb = 0, sysTotalGb = 0;
        try
        {
            string sysRoot = System.IO.Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var di = new DriveInfo(sysRoot);
            if (di.IsReady && di.TotalSize > 0)
            {
                sysUsagePct = Math.Clamp(
                    (di.TotalSize - di.TotalFreeSpace) / (double)di.TotalSize * 100.0, 0, 100);
                sysFreeGb  = di.TotalFreeSpace / 1_073_741_824.0;
                sysTotalGb = di.TotalSize      / 1_073_741_824.0;
            }
        }
        catch { }

        var (rxBps, txBps, adapters) = ReadNetThroughput();

        return new Metrics(cpu, usedGb, totalGb, diskPct, sysUsagePct, ReadGpuPct(),
                           sysFreeGb, sysTotalGb, rxBps, txBps, adapters);
    }

    // Prompt 99: trafico de red por segundo. UNICO dato nuevo del corte. Se calcula por DELTA de
    // los contadores acumulados de los adaptadores entre tick y tick, via
    // System.Net.NetworkInformation (P/Invoke a GetAdaptersAddresses) -- NO por WMI: el ciclo de
    // 1 s no hace ninguna consulta WMI y no debe empezar a hacerlas.
    //
    // Que adaptadores se suman: TODOS los que estan OperationalStatus.Up, descartando Loopback y
    // Tunnel. Se suman entre si, asi que en un equipo con Wi-Fi y Ethernet activos a la vez el
    // numero es el agregado. Salvedad conocida: los adaptadores virtuales que esten Up (Hyper-V,
    // VirtualBox, VPN) tambien entran en la suma.
    //
    // Devuelve (-1, -1, n) cuando NO hay delta valido pero si hay adaptadores: primer tick (recien
    // se toma la linea base, no se inventa un valor) y contador reseteado por reconexion. El caller
    // no mete esas lecturas en el buffer. Con 0 adaptadores devuelve (-1, -1, 0).
    private (double RxBps, double TxBps, int Adapters) ReadNetThroughput()
    {
        long rx = 0, tx = 0;
        int  active = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var tipo = ni.NetworkInterfaceType;
                if (tipo == NetworkInterfaceType.Loopback || tipo == NetworkInterfaceType.Tunnel) continue;
                try
                {
                    var st = ni.GetIPStatistics();
                    rx += st.BytesReceived;
                    tx += st.BytesSent;
                    active++;
                }
                catch { } // un adaptador que no expone estadisticas no invalida al resto
            }
        }
        catch { return (-1, -1, 0); }

        if (active == 0)
        {
            _netPrevRx = _netPrevTx = -1; // al volver a haber red, se rearma la linea base
            return (-1, -1, 0);
        }

        if (_netPrevRx < 0)
        {
            _netPrevRx = rx;
            _netPrevTx = tx;
            return (-1, -1, active); // primer tick: solo linea base
        }

        double dRx = rx - _netPrevRx, dTx = tx - _netPrevTx;
        _netPrevRx = rx;
        _netPrevTx = tx;

        // Un delta negativo significa que el acumulado se reinicio (adaptador reconectado): se
        // descarta la muestra en vez de dibujar un pico invertido.
        if (dRx < 0 || dTx < 0) return (-1, -1, active);

        return (dRx, dTx, active);
    }

    // GPU usage best-effort (fix 30). Windows no expone el uso de GPU tan limpio como CPU/RAM:
    // se suma la utilizacion del engine 3D de "GPU Engine" (approx Task Manager). Counters
    // persistentes entre ticks (para lecturas validas, 1s de separacion) + rebuild periodico por
    // el churn de instancias por-proceso. -1 = categoria no disponible / aun sin lectura estable.
    // Corre dentro de Task.Run (fuera del hilo UI), sin costo perceptible.
    private float ReadGpuPct()
    {
        try
        {
            if (!PerformanceCounterCategory.Exists("GPU Engine")) return -1f;

            if (_gpuRebuildTick++ >= 10)
            {
                _gpuRebuildTick = 0;
                foreach (var c in _gpuCounters) { try { c.Dispose(); } catch { } }
                _gpuCounters.Clear();
                var cat = new PerformanceCounterCategory("GPU Engine");
                foreach (var inst in cat.GetInstanceNames())
                {
                    if (!inst.EndsWith("engtype_3D")) continue;
                    try
                    {
                        var c = new PerformanceCounter("GPU Engine", "Utilization Percentage", inst, readOnly: true);
                        c.NextValue(); // prime: la 1ra lectura de un rate counter es 0
                        _gpuCounters.Add(c);
                    }
                    catch { }
                }
                return _lastGpuPct; // tick de rebuild: counters recien primados -> devolver lo ultimo
            }

            float total = 0f;
            foreach (var c in _gpuCounters)
            {
                try { total += c.NextValue(); } catch { }
            }
            _lastGpuPct = Math.Clamp(total, 0f, 100f);
            return _lastGpuPct;
        }
        catch { return -1f; }
    }

    private float ReadCpuPct()
    {
        NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user);
        long idleT   = NativeMethods.FileTimeToLong(idle);
        long kernelT = NativeMethods.FileTimeToLong(kernel);
        long userT   = NativeMethods.FileTimeToLong(user);

        if (_firstCpuRead)
        {
            _firstCpuRead = false;
            (_prevIdle, _prevKernel, _prevUser) = (idleT, kernelT, userT);
            return 0f;
        }

        long dIdle   = idleT   - _prevIdle;
        long dKernel = kernelT - _prevKernel;
        long dUser   = userT   - _prevUser;
        (_prevIdle, _prevKernel, _prevUser) = (idleT, kernelT, userT);

        long total = dKernel + dUser;
        return total == 0 ? 0f
            : (float)Math.Clamp((1.0 - (double)dIdle / total) * 100.0, 0, 100);
    }

    private static SolidColorBrush ThresholdBrush(double pct, double high, double mid, SolidColorBrush okBrush) =>
        pct > high ? BrushRed : pct > mid ? BrushYellow : okBrush;

    // Fix 30: UpdateThermalDisplay/TempBrush se removieron con Info del sistema (las barras de
    // temperatura CPU/GPU ya no existen). El servicio App.Thermal queda disponible por si el
    // monitoreo de temperaturas se reincorpora (decision PawnIO/LHM, ver PENDIENTES).

    private static void AnimateBar(Border bar, double ratio)
    {
        double max = bar.Parent is Border parent && parent.ActualHeight > 1
            ? parent.ActualHeight : 110;
        double target = Math.Clamp(ratio * max, 0, max);

        bar.BeginAnimation(HeightProperty,
            new DoubleAnimation(target, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
    }

    protected override void OnClosed(EventArgs e)
    {
        _monitorTimer.Stop();
        _procTimer?.Stop();
        _diskCounter?.Dispose();
        foreach (var c in _gpuCounters) { try { c.Dispose(); } catch { } } // fix 30
        base.OnClosed(e);
    }

    // ── Prompt 99: historial circular + grafico de area ──────────────────────────────────────

    // Buffer circular de HistoryCapacity muestras. El indexador va de mas VIEJA (0) a mas nueva.
    private sealed class MetricHistory
    {
        private readonly double[] _buf = new double[HistoryCapacity];
        private int _count, _head;

        internal int Count => _count;

        internal void Add(double v)
        {
            _buf[_head] = v;
            _head = (_head + 1) % _buf.Length;
            if (_count < _buf.Length) _count++;
        }

        internal double this[int i] => _buf[(_head - _count + i + _buf.Length) % _buf.Length];

        internal double Max()
        {
            double m = 0;
            for (int i = 0; i < _count; i++) { double v = this[i]; if (v > m) m = v; }
            return m;
        }

        internal void Clear() { _count = 0; _head = 0; }
    }

    // Grafico de area con linea superior, dibujado como fondo de una card.
    //
    // Que se construye por tick: DOS StreamGeometry (area + linea), ambas congeladas. Nada mas.
    // Que se reutiliza: el Canvas y los dos Path del XAML, el pincel de la linea (SolidColorBrush
    // congelado, creado una vez en el constructor), la lista de puntos (se limpia, no se realoca)
    // y el pincel de relleno, que solo se rearma si cambia el alto del host -- en la practica, una
    // sola vez.
    private sealed class AreaChart
    {
        private const byte FillAlpha = 0x33; // ~20% en la base del area
        private const byte LineAlpha = 0x66; // ~40% en la linea superior, para que se lea la forma

        private readonly Canvas _host;
        private readonly System.Windows.Shapes.Path _fill;
        private readonly System.Windows.Shapes.Path _line;
        private readonly Color _color;
        private readonly List<System.Windows.Point> _pts = new(HistoryCapacity);

        private LinearGradientBrush? _fillBrush;
        private double _fillBrushHeight = -1;

        internal AreaChart(Canvas host, System.Windows.Shapes.Path fill,
                           System.Windows.Shapes.Path line, Color color)
        {
            _host = host; _fill = fill; _line = line; _color = color;

            var stroke = new SolidColorBrush(Color.FromArgb(LineAlpha, color.R, color.G, color.B));
            stroke.Freeze();
            _line.Stroke = stroke;
        }

        internal void Clear()
        {
            _fill.Data = null;
            _line.Data = null;
        }

        internal void Draw(MetricHistory hist, double max)
        {
            double w = _host.ActualWidth, h = _host.ActualHeight;
            // Con menos de 2 muestras no se dibuja nada. w/h en 0 = todavia sin pasada de layout.
            if (w < 2 || h < 2 || hist.Count < 2 || max <= 0) { Clear(); return; }

            // Paso FIJO por muestra y anclado a la derecha (la mas nueva pegada al borde): con el
            // buffer a medio llenar se dibuja solo lo que hay, sin estirar ni rellenar con ceros.
            double step = w / (HistoryCapacity - 1);
            double x0   = w - (hist.Count - 1) * step;

            _pts.Clear();
            for (int i = 0; i < hist.Count; i++)
            {
                double v = Math.Clamp(hist[i] / max, 0, 1);
                _pts.Add(new System.Windows.Point(x0 + i * step, h - v * h));
            }

            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new System.Windows.Point(_pts[0].X, h), isFilled: true, isClosed: true);
                for (int i = 0; i < _pts.Count; i++) ctx.LineTo(_pts[i], true, false);
                ctx.LineTo(new System.Windows.Point(_pts[^1].X, h), true, false);
            }
            area.Freeze();

            var stroke = new StreamGeometry();
            using (var ctx = stroke.Open())
            {
                ctx.BeginFigure(_pts[0], isFilled: false, isClosed: false);
                for (int i = 1; i < _pts.Count; i++) ctx.LineTo(_pts[i], true, false);
            }
            stroke.Freeze();

            EnsureFillBrush(h);
            _fill.Data = area;
            _line.Data = stroke;
        }

        // Degradado vertical del relleno: denso abajo, transparente arriba, para que el texto de
        // la card se lea limpio. Va con MappingMode ABSOLUTO a proposito: si fuera relativo al
        // bounding box del Path, el degradado se reescalaria en cada tick segun el valor maximo
        // dibujado y el fondo "respiraria".
        private void EnsureFillBrush(double h)
        {
            if (_fillBrush is not null && Math.Abs(_fillBrushHeight - h) < 0.5) return;

            var b = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint  = new System.Windows.Point(0, h),
                EndPoint    = new System.Windows.Point(0, 0),
            };
            b.GradientStops.Add(new GradientStop(Color.FromArgb(FillAlpha, _color.R, _color.G, _color.B), 0));
            b.GradientStops.Add(new GradientStop(Color.FromArgb(0,         _color.R, _color.G, _color.B), 1));
            b.Freeze();

            _fillBrush       = b;
            _fillBrushHeight = h;
            _fill.Fill       = b;
        }
    }

    private record struct Metrics(float CpuPct, double RamUsedGb, double RamTotalGb,
                                  double DiskPct, double SysDiskUsagePct, float GpuPct,
                                  double SysDiskFreeGb, double SysDiskTotalGb,
                                  double NetRxBps, double NetTxBps, int NetAdapters);

    // ── System info + Score (2.1) ────────────────────────────────────────────

    private async Task LoadSystemInfoAsync()
    {
        try
        {
            var info = await App.SystemInfo.GetSystemInfoAsync();
            _systemInfo = info;
            PopulateSystemInfoControls(info);
        }
        catch { }
        // Queue score at background priority (same pattern as PS1 Add_ContentRendered)
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(async () => await RunAndDisplayScoreAsync()));

        // Prompt 97: nucleos/hilos y VRAM para las cards de Home, tambien en background.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background,
            new Action(async () => await PopulateHomeHardwareAsync()));

        // Snapshot de arranque: captura async el estado inicial (sin bloquear UI)
        _ = Task.Run(async () =>
        {
            var snap = await App.Snapshots.TakeSnapshotAsync();
            App.SnapshotBefore = snap;
            string boot = snap.BootTimeSec >= 0 ? $"{snap.BootTimeSec}s" : "N/D";
            App.Logger.Log(
                $"Snapshot inicial: Boot {boot} | RAM libre {snap.RamFreeMb} MB | {snap.ProcCount} procesos",
                "info");
        });
    }

    private void PopulateSystemInfoControls(SystemSnapshot info)
    {
        string diskType = info.HasSsd ? "SSD" : "HDD";

        infoOS.Text   = info.OsCaption;
        infoCPU.Text  = info.CpuName;
        infoGPU.Text  = info.GpuName;
        infoRAM.Text  = $"{info.TotalRamGb} GB";
        infoDisk.Text = diskType;
        infoType.Text = info.IsLaptop ? "Laptop" : "PC Escritorio";

        // fix 31: se quito el subtitulo de modelo de las cards de uso (CPU/RAM/GPU) — esa info ya
        // vive en el overlay System Info, era redundante. Las cards quedan con medidor + nombre.
        // Prompt 97: vuelve, pero en el layout horizontal nuevo, donde el ancho alcanza. Los
        // modelos de CPU y GPU son strings largos ("AMD Ryzen 5 5600X 6-Core Processor"): el
        // TextTrimming del XAML los corta y el tooltip guarda el nombre completo.
        lblHomeCpuModel.Text    = info.CpuName.Length > 0 ? info.CpuName : "Procesador no identificado";
        lblHomeCpuModel.ToolTip = info.CpuName.Length > 0 ? info.CpuName : null;
        lblHomeGpuModel.Text    = info.GpuName.Length > 0 ? info.GpuName : "GPU no identificada";
        lblHomeGpuModel.ToolTip = info.GpuName.Length > 0 ? info.GpuName : null;
        lblHomeRamModel.Text    = $"{info.TotalRamGb} GB instalados";

        // HasSsd es un booleano GLOBAL del equipo ("hay al menos un SSD"), no una propiedad de la
        // unidad del sistema: el texto se redacta en esos terminos a proposito, no afirma que C:
        // sea el SSD. Ver el hallazgo del prompt 97.
        // _homeDiskTypeText lo consume el bloque "DISCO DEL SISTEMA" de la columna derecha desde
        // OnMonitorTick (prompt 98: la card de DISCO del monitoreo, que tambien lo mostraba, se
        // retiro; el campo sigue haciendo falta).
        _homeDiskTypeText = info.HasSsd ? "SSD detectado en el equipo" : "Sin SSD detectado";

        if (info.IsLaptop) badgeLaptop.Visibility = Visibility.Visible;
    }

    // Prompt 97: nucleos/hilos del CPU y VRAM de la GPU viven en ExtendedSystemInfo, que hasta
    // ahora solo se cargaba de forma lazy al abrir el overlay System Info. Home los necesita, asi
    // que se pide una vez en segundo plano al arrancar. Reusa el MISMO cache (_extendedInfo): si
    // el overlay se abre despues, no vuelve a consultar WMI.
    private async Task PopulateHomeHardwareAsync()
    {
        try
        {
            _extendedInfo ??= await App.Tuning.GetExtendedInfoAsync();
            var i = _extendedInfo;

            lblHomeCpuDetail.Text = i.CpuCores > 0
                ? $"{i.CpuCores} nucleos - {i.CpuThreads} hilos"
                : "Nucleos no detectados";

            _homeGpuVramText = i.GpuVramMB > 0 ? $"{i.GpuVramMB / 1024.0:F0} GB VRAM" : null;
            // Si el % de GPU no esta disponible, OnMonitorTick reescribe esta linea sumandole el
            // aviso; aca se deja el dato base.
            lblHomeGpuDetail.Text = _homeGpuVramText ?? "VRAM no detectada";
        }
        catch { }
    }

    // ── Home: overlay System Info + card de tweaks activos (fix 30, rediseño prompt 62) ─────
    // El overlay reusa el patron del overlay de consola. Siempre cerrable.
    private void OpenSystemInfoOverlay()
    {
        systemInfoOverlay.Visibility = Visibility.Visible;
        _ = LoadComponentsInfoAsync(); // WMI lazy/cacheado; refresca el estado de HAGS
    }

    private void CloseSystemInfoOverlay()
    {
        systemInfoOverlay.Visibility = Visibility.Collapsed;
    }

    // Card "TWEAKS ACTIVOS" del Home (prompt 62, reemplaza a la vieja "Ultima optimizacion" --
    // esa dependia 100% de BackupSessionInfo/SessionMetadata, el mecanismo del tab Optimizar
    // clasico que el proyecto viene jubilando, ver diagnostico prompt 61). Cuenta cuantos de
    // TweakRegistry.All tienen LeerEstadoAsync() == On ahora mismo, EN VIVO -- a proposito NO
    // reusa AuditResult/RunAuditAsync (la malla de salud): son 17 checks con criterios mas laxos
    // que los 27 toggles reales (ej. CheckSvcXbox tolera 2 de 3, el TweakDefinition exige los 3),
    // mostrar ese numero como "tweaks activos" seria inconsistente con lo que el usuario ve en
    // Tweaks/Network.
    private async Task UpdateActiveTweaksCardAsync()
    {
        if (_activeTweaksCount is int cached)
        {
            RenderActiveTweaksCard(cached, App.Tweaks.All.Count);
            return;
        }
        // Primera vez que hace falta el numero (tipico: el usuario entra a Home antes de haber
        // visitado nunca Tweaks o Network) -- barre los 27 en paralelo (cada LeerEstadoAsync ya es
        // su propio Task.Run, Task.WhenAll no bloquea el hilo UI) y cachea el resultado en memoria
        // para no repetir el barrido en cada visita a Home. Guard contra doble barrido si el
        // usuario rebota a Home varias veces mientras el primero todavia esta en vuelo.
        if (_activeTweaksLoading) return;
        _activeTweaksLoading = true;

        panelHomeTweaksData.Visibility    = Visibility.Collapsed;
        panelHomeTweaksLoading.Visibility = Visibility.Visible;
        try
        {
            // Reintenta si algun Aplicar/Revertir marco el barrido como "sucio" mientras corria
            // (prompt 63) -- tope chico solo como resguardo contra un caso patologico (alguien
            // togglea sin parar durante varios barridos seguidos); en el uso real no deberia hacer
            // falta mas de un reintento, si acaso.
            int on;
            int attempts = 0;
            do
            {
                _activeTweaksDirtyDuringSweep = false;
                var statuses = await Task.WhenAll(App.Tweaks.All.Select(t => t.LeerEstadoAsync()));
                on = statuses.Count(s => s.State == TweakState.On);
            } while (_activeTweaksDirtyDuringSweep && ++attempts < 5);

            _activeTweaksCount = on;
            RenderActiveTweaksCard(on, App.Tweaks.All.Count);
        }
        catch { panelHomeTweaksLoading.Visibility = Visibility.Visible; }
        finally { _activeTweaksLoading = false; }
    }

    private void RenderActiveTweaksCard(int on, int total)
    {
        lblHomeTweaksOn.Text    = $"{on}";
        lblHomeTweaksTotal.Text = $" / {total}";

        // Prompt 97: barra CONTINUA (dos ColumnDefinition en proporcion star), no segmentada. Con
        // 27 tweaks los segmentos quedan en ~8 px y se leen como ruido; la barra segmentada se
        // reservo para las cards de Salud, que tienen entre 3 y 6 checks.
        int off = Math.Max(0, total - on);
        colHomeTweaksOn.Width  = new GridLength(on,  GridUnitType.Star);
        colHomeTweaksOff.Width = new GridLength(off, GridUnitType.Star);

        panelHomeTweaksLoading.Visibility = Visibility.Collapsed;
        panelHomeTweaksData.Visibility    = Visibility.Visible;
    }

    // Prompt 97: bloque RED de la columna derecha. Lee el estado en vivo (nunca cacheado), igual
    // que RefreshDnsCardAsync del tab Network. Los CUATRO estados de DnsState tienen texto propio:
    // ninguno cae en un default generico.
    private async Task RefreshHomeDnsAsync()
    {
        try
        {
            var status = await DnsPresetService.ReadStatusAsync();
            // Prompt 100: el "DNS" pasó a ser prefijo fijo en el XAML, asi que aca queda solo el
            // valor. Los textos de detalle son los del corte 97, sin reescribir.
            (lblHomeDnsValue.Text, lblHomeDnsDetail.Text) = status.State switch
            {
                DnsState.Proveedor      => (status.ProviderName ?? "Proveedor conocido",
                                            "Preset de WinBoost aplicado en todos los adaptadores activos."),
                DnsState.Automatico     => ("Automatico (DHCP)",
                                            "Los DNS los asigna tu router o tu proveedor de internet."),
                DnsState.Personalizado  => ("Personalizado",
                                            "Hay DNS configurados a mano que no coinciden con ningun preset."),
                DnsState.SinAdaptadores => ("Sin adaptadores",
                                            "No se detectaron adaptadores de red activos."),
                _                       => ("--", ""),
            };
            SetDnsDotState(status.State);
        }
        catch
        {
            lblHomeDnsValue.Text  = "--";
            lblHomeDnsDetail.Text = "No se pudo leer la configuracion de DNS.";
            SetDnsDotState(null);
        }
    }

    // Prompt 100: color del punto de estado del DNS. Solo el estado "preset de WinBoost aplicado"
    // pulsa; el resto son puntos fijos. null = no se pudo leer.
    private void SetDnsDotState(DnsState? state)
    {
        dotHomeDns.Fill = state switch
        {
            DnsState.Proveedor                             => BrushGreen,
            DnsState.Automatico or DnsState.Personalizado  => (Brush)FindResource("BrushFgMuted"),
            _                                              => (Brush)FindResource("BrushFgDim"),
        };
        _dnsPulseWanted = state == DnsState.Proveedor;
        UpdateDnsPulse();
    }

    // Arranca o detiene el pulso del punto. Una animacion permanente mantiene despierto el hilo de
    // render de WPF, asi que en una app de optimizacion no puede quedar corriendo porque si:
    // solo pulsa cuando el estado ES verde Y Home es la pestaña visible. Al salir de Home (o al
    // dejar de estar en verde) se corta con BeginAnimation(..., null), que devuelve la propiedad a
    // su valor local -- por eso se reasigna Opacity = 1 despues.
    private void UpdateDnsPulse()
    {
        bool activar = _dnsPulseWanted && mainTabs.SelectedIndex == 1;
        if (activar == _dnsPulseRunning) return;
        _dnsPulseRunning = activar;

        if (!activar)
        {
            dotHomeDns.BeginAnimation(OpacityProperty, null);
            dotHomeDns.Opacity = 1.0;
            return;
        }

        // 1 s de ida + 1 s de vuelta = 2 s por ciclo. Opacidad simple sobre un Ellipse de 8 px:
        // sin efectos, sombras ni blur.
        var pulso = new DoubleAnimation(1.0, 0.35, TimeSpan.FromSeconds(1))
        {
            AutoReverse    = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        dotHomeDns.BeginAnimation(OpacityProperty, pulso);
    }

    // Ajusta el cache +1/-1 cuando Aplicar/Revertir cambia el estado REAL de un tweak (comparado
    // contra el ultimo estado conocido de ese Id, no contra lo que el usuario intento hacer -- un
    // Revertir no-op o un Aplicar que fallo no deben mover el contador). Si el cache todavia no se
    // calculo ni una vez (_activeTweaksCount null), no hay nada que ajustar todavia -- pero si un
    // barrido esta en vuelo en ese momento, igual se marca sucio (ver _activeTweaksDirtyDuringSweep)
    // para que ese barrido se descarte y se repita en vez de cachear un numero que ya sabe que no
    // incluyo este cambio.
    private void AdjustActiveTweaksCache(string id, TweakState newState)
    {
        if (_activeTweaksLoading) _activeTweaksDirtyDuringSweep = true;
        if (_activeTweaksCount is not int count) return;
        bool wasOn = _lastKnownTweakState.TryGetValue(id, out var previous) && previous == TweakState.On;
        bool isOn  = newState == TweakState.On;
        if (wasOn != isOn) _activeTweaksCount = count + (isOn ? 1 : -1);
    }

    // Prompt 75: "Limpieza profunda de cache" dejo de ser una card propia en Herramientas.
    // Ahora es el checkbox "Cache profunda" de la seccion Limpieza -- lo dispara
    // OptimizationService.CleanupTweaks -> MaintenanceService.DeepCleanAsync, con el aviso de
    // impacto alto (reinicio del Explorador) en ConfirmOptimizationDialog. El handler
    // DeepCleanAsync() de MainWindow se elimino (sin otro caller).

    private static SolidColorBrush BrushFromHex(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private async Task RunAndDisplayScoreAsync()
    {
        try
        {
            var result       = await App.SystemInfo.RunAuditAsync();
            _lastAuditResult = result;
            UpdateScoreWidget(result);
            UpdateScorePanel(result);
        }
        catch { }
        // Primer uso: lanzar onboarding ya con hardware + score disponibles (5.2)
        MaybeShowOnboarding();
    }

    // ── Primer uso + onboarding (5.2, modulos 15A/15B) ───────────────────────

    // Mirror de Test-FirstRun + el disparo de Show-OnboardingDialog del PS1.
    // El estado de primer uso vive en settings.json (FirstRunCompleted).
    private void MaybeShowOnboarding()
    {
        if (_onboardingChecked) return;
        _onboardingChecked = true;

        if (App.Settings.Current.FirstRunCompleted) return;

        var info     = _systemInfo;
        int score    = _lastAuditResult?.Score ?? 0;
        string cpu   = info?.CpuName ?? "N/D";
        string gpu   = info?.GpuName ?? "N/D";
        int ram      = info?.TotalRamGb ?? 0;
        string disk  = (info?.HasSsd ?? false) ? "SSD" : "HDD";
        bool laptop  = info?.IsLaptop ?? false;

        try
        {
            // Prompt 66: el wizard ya no elige ni aplica ningun preset (ese paso se saco --
            // aplicaba los checkboxes del tab Optimizar clasico, retirado en este mismo corte).
            var dlg = new OnboardingDialog(cpu, gpu, ram, disk, laptop, score) { Owner = this };
            dlg.ShowDialog();

            if (dlg.Completed)
            {
                App.Settings.Current.FirstRunCompleted = true;   // Set-FirstRunComplete
                App.Settings.Save();
                App.Logger.Log("Onboarding completado", "ok");
            }
        }
        catch { }
    }

    private async Task RecalcScoreAsync()
    {
        btnRecalcScore.IsEnabled  = false;
        lblHomeScoreLabel.Text    = "Recalculando...";
        try
        {
            var result                 = await App.SystemInfo.RunAuditAsync();
            _lastAuditResult           = result;
            scoreDeltaBadge.Visibility = Visibility.Collapsed;
            UpdateScoreWidget(result);
            UpdateScorePanel(result);
            AnimateScoreCount(0, result.Score, 700);
        }
        catch { }
        finally { btnRecalcScore.IsEnabled = true; }
    }

    private void UpdateScoreWidget(AuditResult r)
    {
        var brush = ScoreBrush(r.Score);
        lblScoreValue.Text       = $"{r.Score}";
        lblScoreValue.Foreground = brush;
        scoreBar.Background      = brush;
        scoreBar.Opacity         = Math.Max(0.15, r.Score / 100.0);
        scoreWidget.BorderBrush  = brush;

        string label = r.Score >= 75 ? "Sistema bien optimizado"
                     : r.Score >= 45 ? "Optimizacion parcial"
                     : "Sin optimizar";
        lblScoreTooltipTitle.Text = $"{label}  ({r.Score}/100)";

        string detail = string.Join("  |  ", r.ByCategory.OrderBy(kv => kv.Key)
            .Select(kv => $"{kv.Key}: {kv.Value}"));
        var failLines = r.Items.Where(i => !i.Ok).Take(5).Select(i => $"  - {i.Label}");
        lblScoreTooltipDetail.Text = detail
            + (failLines.Any() ? "\nPendientes:\n" + string.Join("\n", failLines)
                               : "\nTodo optimizado.");
    }

    // Fix 30: alimenta la MALLA DE SALUD del Home (ex panel de barras de Info del sistema).
    // Nombre conservado para no tocar los callers (RunAndDisplayScoreAsync / RecalcScoreAsync /
    // OnMainTabsSelectionChanged).
    private void UpdateScorePanel(AuditResult r)
    {
        lblHomeScore.Text       = $"{r.Score}";
        lblHomeScore.Foreground = ScoreBrush(r.Score);
        lblHomeScoreLabel.Text  = r.Score >= 75 ? "Sistema bien optimizado"
                                : r.Score >= 45 ? "Optimizacion parcial - hay margen de mejora"
                                : "Sistema sin optimizar";

        // Insights derivados del estado REAL. El insight afirmativo (completa) o el de revisar
        // (incompleta) segun la fraccion. Privacidad: con el fix 32 (CheckTasks independiente del
        // idioma) 4/4 pasa a afirmativo; el texto prudente ("Revisa...") solo queda si por algun
        // motivo la categoria quedara incompleta.
        SetHealthCard(r, "Rendimiento", lblHomeRendStatus, lblHomeRendFrac, lblHomeRendInsight,
                      segHomeRend, BrushGreen, "Todos los tweaks de rendimiento aplicados",
                      "Hay tweaks de rendimiento sin aplicar");
        SetHealthCard(r, "Privacidad", lblHomePrivStatus, lblHomePrivFrac, lblHomePrivInsight,
                      segHomePriv, BrushYellow, "Telemetria y tareas de diagnostico deshabilitadas",
                      "Revisa esta categoria para reforzar tu privacidad");
        SetHealthCard(r, "Red", lblHomeRedStatus, lblHomeRedFrac, lblHomeRedInsight,
                      segHomeRed, BrushFromHex("#00C8FF"), "Conectividad optimizada",
                      "Hay optimizaciones de red pendientes");
        SetHealthCard(r, "Servicios", lblHomeServStatus, lblHomeServFrac, lblHomeServInsight,
                      segHomeServ, BrushFromHex("#A855F7"), "Servicios innecesarios deshabilitados",
                      "Hay servicios innecesarios activos");
    }

    // Una card de la malla: fraccion real (ok/total) + estado OPTIMO/REVISAR + insight.
    private void SetHealthCard(AuditResult r, string category, TextBlock status, TextBlock frac,
                               TextBlock insight, Grid segments, SolidColorBrush completeColor,
                               string okInsight, string reviewInsight)
    {
        var items = r.Items.Where(i => i.Category == category).ToList();
        int ok    = items.Count(i => i.Ok);
        int total = items.Count;
        bool complete = total > 0 && ok == total;

        frac.Text         = $"{ok}/{total}";
        status.Text       = complete ? "OPTIMO" : "REVISAR";
        status.Foreground = complete ? completeColor : BrushYellow;
        insight.Text      = complete ? okInsight : reviewInsight;

        // Prompt 98: la barra usa SIEMPRE el color de IDENTIDAD de la categoria (completeColor:
        // verde Rendimiento, ambar Privacidad, cyan Red, violeta Servicios), nunca el de estado.
        // Antes (prompt 97) copiaba el pincel del badge, asi que cualquier categoria en "REVISAR"
        // salia ambar y Rendimiento terminaba indistinguible de Privacidad. La division queda:
        // la barra comunica CANTIDAD e IDENTIDAD, el badge de arriba a la derecha comunica ESTADO.
        RenderSegmentBar(segments, ok, total, completeColor);
    }

    // Prompt 97: barra segmentada de las cards de Salud. La cantidad de segmentos sale del total
    // REAL de la categoria (Rendimiento 6, Privacidad 4, Red 3, Servicios 4 en AuditDefs), no de
    // un numero fijo -- si el dia de mañana se agrega un check, la barra lo refleja sola.
    private void RenderSegmentBar(Grid host, int ok, int total, Brush onBrush)
    {
        host.ColumnDefinitions.Clear();
        host.Children.Clear();
        if (total <= 0) return;

        var offBrush = (Brush)FindResource("BrushCtrl");
        for (int i = 0; i < total; i++)
        {
            host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var seg = new Border
            {
                CornerRadius = new CornerRadius(2),
                Background   = i < ok ? onBrush : offBrush,
                Margin       = new Thickness(i == 0 ? 0 : 3, 0, 0, 0),
            };
            Grid.SetColumn(seg, i);
            host.Children.Add(seg);
        }
    }

    private void OnMainTabsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != mainTabs) return;

        // Prompt 104: la ficha de detalle vive dentro del tab Tweaks, asi que al cambiar de tab
        // deja de verse sola -- pero _tweakDetailDef seguiria apuntando al tweak y RenderTweakDetail
        // Estado seguiria escribiendo en controles ocultos en cada Aplicar/Revertir hecho desde
        // Network. Se cierra de verdad, sin estado colgado.
        if (mainTabs.SelectedIndex != 7 && _tweakDetailDef is not null) CloseTweakDetail();

        // Tab Herramientas (0, era 1 -- prompt 66 retiro el tab Optimizar clasico, indice 0
        // original): carga lazy de procesos pesados la primera vez + arranca el auto-refresh (ON
        // por defecto). El scan corre async, no traba la UI.
        if (mainTabs.SelectedIndex == 0 && !_procLoaded)
        {
            _procLoaded = true;
            _ = InitProcessesAsync();
        }

        // Tab Home (1, era 2, fix 30): refresca la malla de salud + la card de tweaks activos
        // (prompt 62). (Los componentes ya NO se cargan aca: viven en el overlay System Info, que
        // los pide al abrirse.)
        if (mainTabs.SelectedIndex == 1)
        {
            if (_lastAuditResult is { } r)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => UpdateScorePanel(r)));
            _ = UpdateActiveTweaksCardAsync();
            // Prompt 97: el bloque RED se relee en cada entrada a Home -- el usuario puede haber
            // cambiado el DNS desde Network entre una visita y la siguiente.
            _ = RefreshHomeDnsAsync();
        }
        // Prompt 100: el pulso del punto de DNS solo corre con Home a la vista. Se evalua en CADA
        // cambio de pestaña, no solo al entrar, para que salir de Home lo apague.
        UpdateDnsPulse();

        // Tab Arranque (2, era 3): carga lazy de la lista de startup la primera vez
        if (mainTabs.SelectedIndex == 2 && !_startupLoaded)
        {
            _startupLoaded = true;
            _ = RefreshStartupAsync();
        }

        // Tab Bloatware (3, era 4): escanea lazy la primera vez (el scan enumera AppX y
        // tarda; dispararlo aca y no en el arranque evita penalizar el startup).
        // El boton "Actualizar lista" sigue refrescando manualmente despues.
        if (mainTabs.SelectedIndex == 3 && !_bloatLoaded)
        {
            _bloatLoaded = true;
            _ = ScanBloatwareAsync();
        }

        // Tab Historial (4, era 5): carga lazy la primera vez
        if (mainTabs.SelectedIndex == 4 && !_historyLoaded)
        {
            _historyLoaded = true;
            _ = RefreshHistoryAsync();
        }

        // Tab Ajustes (5, era 6): calcula el tamano de la carpeta de backups la primera vez
        // (async, fuera del hilo UI; BUG 3)
        if (mainTabs.SelectedIndex == 5 && !_settingsLoaded)
            _ = LoadBackupInfoAsync();

        // Tab Tweaks (7, era 8 -- prompt 66 retiro el tab Optimizar clasico): carga lazy de las
        // cards (App.Tweaks.All filtrado a Categoria!="Red", 24 de las 27 del registro --
        // Nagle/TCP/DisableIPv6 viven en Network) + estado real la primera vez
        if (mainTabs.SelectedIndex == 7 && !_tweaksLoaded)
        {
            _tweaksLoaded = true;
            _ = LoadTweaksTabAsync();
        }

        // Tab Network (8, era 9, Fase C Paso 1): carga lazy de las cards de categoria Red
        // (Nagle/TCP mudados desde Tweaks + DisableIPv6 nuevo) + estado real la primera vez.
        if (mainTabs.SelectedIndex == 8 && !_networkLoaded)
        {
            _networkLoaded = true;
            _ = LoadNetworkTabAsync();
        }

        // Tab Limpieza (9, era 10, Fase C Paso 3): carga lazy -- solo necesita saber si hay SSD
        // para deshabilitar el checkbox de Prefetch (WMI, evitar la consulta en cada apertura de tab).
        if (mainTabs.SelectedIndex == 9 && !_limpiezaLoaded)
        {
            _limpiezaLoaded = true;
            _ = LoadLimpiezaTabAsync();
        }
    }

    private void AnimateScoreCount(int from, int to, int durationMs = 800)
    {
        int steps    = 20;
        int interval = Math.Max(20, durationMs / steps);
        int step     = 0;
        var timer    = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(interval) };
        timer.Tick += (_, _) =>
        {
            step++;
            double progress = Math.Min(1.0, (double)step / steps);
            double eased    = 1.0 - Math.Pow(1.0 - progress, 3);
            lblHomeScore.Text = $"{from + (int)Math.Round((to - from) * eased)}"; // score del Home (fix 30)
            if (progress >= 1.0) timer.Stop();
        };
        timer.Start();
    }

    private static SolidColorBrush ScoreBrush(int score) =>
        score >= 75 ? BrushGreen : score >= 45 ? BrushYellow : BrushRed;

    // ── Procesos (2.4) ───────────────────────────────────────────────────────

    // Mirror de Refresh-ProcessList del PS1 (módulo 5B).
    private async Task RefreshProcessListAsync()
    {
        if (_procRefreshing) return;
        _procRefreshing        = true;
        lblProcsStatus.Text    = "Actualizando...";
        try
        {
            bool showSys = chkShowSysProcs.IsChecked == true;
            var  procs   = await App.Processes.GetHeavyProcessesAsync(15, showSys);

            float cpuTotal = procs.Sum(p => p.CpuPct);
            lblProcsCpuTotal.Text = $"{Math.Round(cpuTotal, 1)}%";
            lblProcsCount.Text    = $"{procs.Count}";

            RenderProcessList(procs);

            lblProcsStatus.Text = $"Actualizado {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error al actualizar procesos: {ex.Message}", "err");
            lblProcsStatus.Text = "Error — ver consola";
        }
        finally { _procRefreshing = false; }
    }

    // Mirror de Render-ProcessList del PS1 (módulo 5B).
    // Construye las filas de la lista de procesos en código (mismo layout que el PS1).
    private void RenderProcessList(IReadOnlyList<ProcessEntry> procs)
    {
        icProcs.Items.Clear();

        if (procs.Count == 0)
        {
            var empty = new TextBlock
            {
                Text       = "Sin actividad pesada",
                Foreground = BrushGray,
                FontSize   = 13,
                Margin     = new Thickness(16, 20, 16, 20),
            };
            icProcs.Items.Add(empty);
            return;
        }

        var styleDanger = (Style)FindResource("BtnDanger");

        foreach (var p in procs)
        {
            // ── Row border ──────────────────────────────────────────────────
            var rowBdr = new Border
            {
                Padding         = new Thickness(14, 6, 14, 6),
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush     = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
                Background      = p.IsSystem
                    ? new SolidColorBrush(Color.FromRgb(0x0A, 0x0A, 0x0F))
                    : null,
            };

            // ── Grid 6 columns: Name | PID | CPU% | RAM | Company | Action ─
            var grid = new Grid();
            foreach (var w in new double[] { 160, 55, 90, 90 })
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(85) });

            // Col 0 — Name + description
            var namePanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameTxt   = new TextBlock
            {
                Text          = p.Name,
                FontSize      = 12,
                FontWeight    = FontWeights.SemiBold,
                Foreground    = p.IsSystem ? BrushGray : new SolidColorBrush(Colors.White),
                TextTrimming  = TextTrimming.CharacterEllipsis,
            };
            namePanel.Children.Add(nameTxt);
            if (!string.IsNullOrEmpty(p.Description))
            {
                namePanel.Children.Add(new TextBlock
                {
                    Text         = p.Description,
                    FontSize     = 10,
                    Foreground   = BrushGray,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            Grid.SetColumn(namePanel, 0);

            // Col 1 — PID
            var pidTxt = new TextBlock
            {
                Text              = $"{p.Pid}",
                FontSize          = 11,
                Foreground        = BrushGray,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(pidTxt, 1);

            // Col 2 — CPU% + mini bar
            var cpuBrush = p.CpuPct >= 50 ? BrushRed : p.CpuPct >= 20 ? BrushYellow : BrushBlue;
            var cpuPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            cpuPanel.Children.Add(new TextBlock
            {
                Text       = $"{p.CpuPct}%",
                FontSize   = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = cpuBrush,
            });

            // Mini bar using a 2-column star grid (mirrors PS1 cpuBarGrid)
            float cpuClamped = Math.Clamp(p.CpuPct, 0, 100);
            var   barGrid    = new Grid { Height = 3, Margin = new Thickness(0, 2, 8, 0) };
            barGrid.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(cpuClamped, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition
                { Width = new GridLength(Math.Max(0, 100 - cpuClamped), GridUnitType.Star) });
            var bdrFill  = new Border
                { Background = cpuBrush, CornerRadius = new CornerRadius(2) };
            var bdrEmpty = new Border
                { Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
                  CornerRadius = new CornerRadius(2) };
            Grid.SetColumn(bdrFill,  0);
            Grid.SetColumn(bdrEmpty, 1);
            barGrid.Children.Add(bdrFill);
            barGrid.Children.Add(bdrEmpty);
            cpuPanel.Children.Add(barGrid);
            Grid.SetColumn(cpuPanel, 2);

            // Col 3 — RAM
            var ramBrush = p.RamMb >= 1024 ? BrushRed : p.RamMb >= 300 ? BrushYellow : BrushGreen;
            string ramLabel = p.RamMb >= 1024
                ? $"{Math.Round(p.RamMb / 1024f, 1)} GB"
                : $"{p.RamMb} MB";
            var ramTxt = new TextBlock
            {
                Text              = ramLabel,
                FontSize          = 11,
                Foreground        = ramBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(ramTxt, 3);

            // Col 4 — Company / path (star column)
            var companyTxt = new TextBlock
            {
                Text              = !string.IsNullOrEmpty(p.Company) ? p.Company : p.Path,
                FontSize          = 10,
                Foreground        = BrushGray,
                TextTrimming      = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin            = new Thickness(8, 0, 8, 0),
            };
            Grid.SetColumn(companyTxt, 4);

            // Col 5 — Kill button or "Sistema" badge
            if (!p.IsSystem)
            {
                int  capturedPid  = p.Pid;
                string capturedName = p.Name;
                var  killBtn = new Button
                {
                    Content             = "Terminar",
                    Style               = styleDanger,
                    Tag                 = capturedPid,
                    Padding             = new Thickness(8, 3, 8, 3),
                    FontSize            = 10,
                    VerticalAlignment   = VerticalAlignment.Center,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    ToolTip             = $"Terminar {capturedName} (PID {capturedPid})",
                };
                killBtn.Click += async (_, _) => await OnKillProcessAsync(capturedPid, capturedName);
                Grid.SetColumn(killBtn, 5);
                grid.Children.Add(killBtn);
            }
            else
            {
                var sysBdr = new Border
                {
                    CornerRadius        = new CornerRadius(3),
                    Padding             = new Thickness(6, 3, 6, 3),
                    VerticalAlignment   = VerticalAlignment.Center,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Background          = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x2A)),
                    Child = new TextBlock
                    {
                        Text       = "Sistema",
                        FontSize   = 10,
                        Foreground = BrushGray,
                    },
                };
                Grid.SetColumn(sysBdr, 5);
                grid.Children.Add(sysBdr);
            }

            grid.Children.Add(namePanel);
            grid.Children.Add(pidTxt);
            grid.Children.Add(cpuPanel);
            grid.Children.Add(ramTxt);
            grid.Children.Add(companyTxt);

            rowBdr.Child = grid;
            icProcs.Items.Add(rowBdr);
        }
    }

    // Carga lazy de la tab Herramientas (mirror del patron usado en Bloatware):
    // trae la lista una vez al entrar y, si el auto-refresh esta habilitado en
    // settings (ON por defecto), arranca el timer. Todo async, no traba la UI.
    private async Task InitProcessesAsync()
    {
        await RefreshProcessListAsync();
        if (App.Settings.Current.ProcAutoRefresh && !_procTimerRunning)
            StartProcTimer();
    }

    // Mirror de Start-ProcTimer / Stop-ProcTimer del PS1.
    private void ToggleProcTimer()
    {
        if (_procTimerRunning) StopProcTimer();
        else                   StartProcTimer();
        // Persistir la eleccion del usuario (default ON al primer arranque)
        App.Settings.Current.ProcAutoRefresh = _procTimerRunning;
        App.Settings.Save();
    }

    private void StartProcTimer()
    {
        if (_procTimerRunning) return;
        int sec = App.Settings.Current.ProcRefreshSec > 0
            ? App.Settings.Current.ProcRefreshSec : ProcTimerIntervalSec;
        _procTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(sec) };
        _procTimer.Tick += async (_, _) => await RefreshProcessListAsync();
        _procTimer.Start();
        _procTimerRunning              = true;
        btnToggleProcTimer.Content     = "Auto-refresh ON";
        btnToggleProcTimer.Foreground  = BrushBlue;
    }

    private void StopProcTimer()
    {
        if (!_procTimerRunning) return;
        _procTimer?.Stop();
        _procTimerRunning              = false;
        btnToggleProcTimer.Content     = "Auto-refresh OFF";
        btnToggleProcTimer.Foreground  = BrushGray;
    }

    // ── Dispositivos + Drivers (2.5) ─────────────────────────────────────────

    // Mirror de Scan-DeviceProblems del PS1 (módulo F1.7).
    private async Task ScanDevicesAsync()
    {
        btnScanDevices.IsEnabled     = false;
        lblDeviceProblemsStatus.Text = "Escaneando...";
        try
        {
            var devs = await App.Devices.GetProblemDevicesAsync();
            RenderProblemDevices(devs);
            int n = devs.Count;
            badgeDeviceProblems.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
            lblDeviceProblemsStatus.Text   = n == 0
                ? "Sin problemas"
                : $"{n} dispositivo(s) con problemas";
        }
        catch
        {
            lblDeviceProblemsStatus.Text = "Error al escanear";
        }
        finally { btnScanDevices.IsEnabled = true; }
    }

    // Mirror de Render-ProblemDevices del PS1.
    // Grid 3 columnas: Nombre (Star) | Status badge (120) | Código (80)
    private void RenderProblemDevices(IReadOnlyList<ProblemDevice> devices)
    {
        icDeviceProblems.Items.Clear();

        if (devices.Count == 0)
        {
            icDeviceProblems.Items.Add(new TextBlock
            {
                Text       = "Sin problemas detectados — todos los dispositivos responden correctamente.",
                Foreground = BrushGreen,
                FontSize   = 12,
                Margin     = new Thickness(8, 16, 8, 16),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var dev in devices)
        {
            bool  isError   = dev.Status == "Error";
            var   bgColor   = Color.FromRgb(isError ? (byte)0x2A : (byte)0x2A,
                                             isError ? (byte)0x0A : (byte)0x1A,
                                             isError ? (byte)0x0A : (byte)0x00);
            var   fgColor   = isError
                ? Color.FromRgb(0xEF, 0x44, 0x44)
                : Color.FromRgb(0xF5, 0x9E, 0x0B);

            var rowBdr = new Border
            {
                Padding         = new Thickness(8, 6, 8, 6),
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush     = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });

            // Col 0 — device name
            var lblName = new TextBlock
            {
                Text              = dev.FriendlyName,
                FontSize          = 12,
                Foreground        = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)),
                TextTrimming      = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(lblName, 0);

            // Col 1 — status badge
            var statusBdr = new Border
            {
                CornerRadius      = new CornerRadius(4),
                Padding           = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Background        = new SolidColorBrush(bgColor),
                Child = new TextBlock
                {
                    Text       = dev.Status,
                    FontSize   = 11,
                    Foreground = new SolidColorBrush(fgColor),
                },
            };
            Grid.SetColumn(statusBdr, 1);

            // Col 2 — error code
            var codeTxt = new TextBlock
            {
                Text                = $"{dev.ErrorCode}",
                FontSize            = 11,
                Foreground          = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment   = VerticalAlignment.Center,
            };
            Grid.SetColumn(codeTxt, 2);

            grid.Children.Add(lblName);
            grid.Children.Add(statusBdr);
            grid.Children.Add(codeTxt);
            rowBdr.Child = grid;
            icDeviceProblems.Items.Add(rowBdr);
        }
    }

    // ── Mantenimiento automatico (4.3; seccion Limpieza desde el prompt 75) ──────────────────
    // El XAML de esta seccion se movio de Herramientas a Limpieza en el prompt 75. Estos metodos
    // no cambiaron: operan sobre los mismos controles x:Name (tglMaintenance, cboMaintFreq/Hour,
    // chkMaint*, lblLastMaint/NextMaint/MaintStatus, btnRunMaintNow), solo que ahora viven en otra
    // parte del arbol visual. UpdateMaintUIAsync se sigue llamando al arrancar la app (constructor),
    // no atado a visitar ningun tab.

    private static readonly SolidColorBrush BrushMaintOnBg  = FreezeBrush(Color.FromRgb(0x12, 0x2A, 0x12));
    private static readonly SolidColorBrush BrushMaintOffBg = FreezeBrush(Color.FromRgb(0x1E, 0x1E, 0x1E));
    private static readonly SolidColorBrush BrushMaintFg    = FreezeBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));

    // Mirror de Update-MaintUI del PS1.
    private async Task UpdateMaintUIAsync()
    {
        // Deshabilitar TRIM si el equipo no tiene SSD (igual que el PS1)
        var sysInfo = _systemInfo ?? await App.SystemInfo.GetSystemInfoAsync();
        _systemInfo = sysInfo;
        if (!sysInfo.HasSsd)
        {
            chkMaintTRIM.IsChecked = false;
            chkMaintTRIM.IsEnabled = false;
        }

        var info = await App.Maintenance.GetTaskAsync();

        if (info.Exists && info.Enabled)
        {
            tglMaintenance.Content    = "Desactivar";
            tglMaintenance.Background = BrushMaintOnBg;
            tglMaintenance.Foreground = BrushGreen;
            lblMaintStatus.Text       = "Activo";
            lblMaintStatus.Foreground = BrushGreen;
            btnRunMaintNow.IsEnabled  = true;
        }
        else
        {
            tglMaintenance.Content    = "Activar";
            tglMaintenance.Background = BrushMaintOffBg;
            tglMaintenance.Foreground = BrushMaintFg;
            lblMaintStatus.Text       = info.Exists ? "Desactivado" : "No configurado";
            lblMaintStatus.Foreground = BrushGray;
            btnRunMaintNow.IsEnabled  = false;
        }

        lblLastMaint.Text = info.LastRun is { } lr
            ? $"Ultimo mantenimiento: {lr:dd/MM/yyyy HH:mm}"
            : "Ultimo mantenimiento: Nunca";
        lblNextMaint.Text = info.NextRun is { } nr
            ? $"Proximo: {nr:dd/MM/yyyy HH:mm}"
            : "Proximo: --";

        cboMaintHour.IsEnabled = cboMaintFreq.SelectedIndex != 2;
    }

    // Mirror del Add_Click de tglMaintenance del PS1.
    private async Task ToggleMaintenanceAsync()
    {
        // Gate Pro: mantenimiento automatico (5.1)
        if (LockProFeature("Mantenimiento automatico")) return;

        tglMaintenance.IsEnabled = false;
        try
        {
            var info = await App.Maintenance.GetTaskAsync();
            if (info.Exists && info.Enabled)
            {
                await App.Maintenance.RemoveTaskAsync();
            }
            else
            {
                string freq = cboMaintFreq.SelectedIndex switch
                {
                    0 => "Daily",
                    2 => "AtStartup",
                    _ => "Weekly",
                };
                int hour = cboMaintHour.SelectedIndex < 0 ? 10 : cboMaintHour.SelectedIndex;
                bool ok = await App.Maintenance.CreateTaskAsync(freq, hour);
                if (!ok)
                    System.Windows.MessageBox.Show(
                        "No se pudo registrar la tarea de mantenimiento.\n\n" +
                        "Asegurate de ejecutar WinBoost como administrador.",
                        "WinBoost - Mantenimiento",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error en mantenimiento: {ex.Message}", "err");
        }

        await UpdateMaintUIAsync();
        tglMaintenance.IsEnabled = true;
    }

    // Mirror del Add_Click de btnRunMaintNow del PS1.
    private async Task RunMaintenanceNowAsync()
    {
        // Gate Pro: mantenimiento automatico (5.1)
        if (LockProFeature("Mantenimiento automatico")) return;

        btnRunMaintNow.IsEnabled  = false;
        lblMaintStatus.Text       = "Ejecutando...";
        lblMaintStatus.Foreground = BrushGray;

        try
        {
            bool hasSsd = (_systemInfo ?? await App.SystemInfo.GetSystemInfoAsync()).HasSsd;
            var result = await App.Maintenance.RunCycleAsync(
                temp:    chkMaintTemp.IsChecked    == true,
                recycle: chkMaintRecycle.IsChecked == true,
                dns:     chkMaintDNS.IsChecked     == true,
                trim:    chkMaintTRIM.IsChecked    == true,
                hasSsd:  hasSsd);

            double mb = Math.Round(result.FreedMb, 1);
            lblMaintStatus.Text       = $"Completado  {mb} MB liberados";
            lblMaintStatus.Foreground = BrushGreen;
            lblLastMaint.Text         = $"Ultimo mantenimiento: {DateTime.Now:dd/MM/yyyy HH:mm}";

            ShowToast($"Mantenimiento completado. {mb} MB liberados.");
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error en mantenimiento: {ex.Message}", "err");
            lblMaintStatus.Text       = "Error en mantenimiento";
            lblMaintStatus.Foreground = BrushRed;
        }
        finally { btnRunMaintNow.IsEnabled = true; }
    }

    // ── Historial + score history (4.6) ──────────────────────────────────────

    // Refresca lista de sesiones + cards de estadisticas + mini grafico.
    private async Task RefreshHistoryAsync()
    {
        lblHistoryStatus.Text = "Cargando...";
        try
        {
            var sessions = await Task.Run(() => App.Backup.GetBackupSessions());
            RenderHistoryItems(sessions);

            var stats   = await App.History.GetHistoryStatsAsync();
            UpdateHistoryStats(stats);

            var history = await App.History.GetSessionHistoryAsync();
            RenderScoreHistory(history);

            lblHistoryStatus.Text = sessions.Count == 0
                ? "Sin sesiones guardadas"
                : $"{sessions.Count} sesion(es) guardada(s)";
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error cargando historial: {ex.Message}", "err");
            lblHistoryStatus.Text = "Error - ver consola";
        }
    }

    // Mirror de Render-HistoryItems del PS1.
    // Grid 6 cols: Fecha(150) | Preset(90) | Acciones(70) | MB(75) | Estado(Star) | Revertir(110)
    private void RenderHistoryItems(IReadOnlyList<BackupSessionInfo> sessions)
    {
        icHistory.Items.Clear();
        rtbRestoreLog.Document.Blocks.Clear();
        lblRestoreLog.Text = "Sin actividad";

        if (sessions.Count == 0)
        {
            icHistory.Items.Add(new TextBlock
            {
                Text         = "Sin historial — Ejecuta una optimizacion para crear la primera sesion de backup.",
                Foreground   = BrushGray,
                FontSize     = 12,
                Margin       = new Thickness(8, 24, 8, 24),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        for (int i = 0; i < sessions.Count; i++)
        {
            var s       = sessions[i];
            bool isFirst = i == 0;

            var rowBdr = new Border
            {
                Padding         = new Thickness(14, 8, 14, 8),
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush     = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
                Background      = isFirst ? new SolidColorBrush(Color.FromRgb(0x0D, 0x1A, 0x0D)) : null,
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(75) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });

            // Col 0 — Fecha
            var tsTxt = new TextBlock
            {
                Text              = s.Timestamp,
                FontSize          = 11,
                Foreground        = new SolidColorBrush(isFirst
                    ? Color.FromRgb(0xEE, 0xEE, 0xEE) : Color.FromRgb(0xCC, 0xCC, 0xCC)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tsTxt, 0);

            // Col 1 — Preset badge
            var (presetBg, presetFg) = s.Preset switch
            {
                "Gaming"        => (Color.FromRgb(0x0D, 0x1F, 0x2D), Color.FromRgb(0x00, 0xC8, 0xFF)),
                "Productividad" => (Color.FromRgb(0x1A, 0x1A, 0x0D), Color.FromRgb(0xF5, 0x9E, 0x0B)),
                "Conservador"   => (Color.FromRgb(0x1A, 0x0D, 0x1A), Color.FromRgb(0xA8, 0x55, 0xF7)),
                _               => (Color.FromRgb(0x1A, 0x1A, 0x1A), Color.FromRgb(0x88, 0x88, 0x88)),
            };
            var presetBdr = new Border
            {
                CornerRadius        = new CornerRadius(3),
                Padding             = new Thickness(6, 2, 6, 2),
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Background          = new SolidColorBrush(presetBg),
                Child = new TextBlock { Text = s.Preset, FontSize = 10, Foreground = new SolidColorBrush(presetFg) },
            };
            Grid.SetColumn(presetBdr, 1);

            // Col 2 — Acciones
            var actTxt = new TextBlock
            {
                Text              = $"{s.Actions} acc.",
                FontSize          = 11,
                Foreground        = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(actTxt, 2);

            // Col 3 — MB liberados
            var mbTxt = new TextBlock
            {
                Text              = $"{s.FreedMb} MB",
                FontSize          = 11,
                Foreground        = BrushGreen,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(mbTxt, 3);

            // Col 4 — Estado. Prompt 69: una sesion de Bloatware (solo bloatware_removed.json)
            // se rotula "Bloatware" en vez del generico "Sin metadata" -- asi la fila se lee
            // como registro coherente y el hueco de la columna Accion (sin boton) tiene sentido.
            var (stateBg, stateFg, stateLbl) = s.IsBloatwareOnly
                ? (Color.FromRgb(0x1A, 0x1A, 0x1A), Color.FromRgb(0x88, 0x88, 0x88), "Bloatware")
                : s.HasMeta
                    ? (Color.FromRgb(0x0A, 0x2A, 0x0A), Color.FromRgb(0x22, 0xC5, 0x5E), "Completo")
                    : (Color.FromRgb(0x2A, 0x2A, 0x0A), Color.FromRgb(0xF5, 0x9E, 0x0B), "Sin metadata");
            var stateBdr = new Border
            {
                CornerRadius        = new CornerRadius(3),
                Padding             = new Thickness(6, 2, 6, 2),
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Margin              = new Thickness(8, 0, 0, 0),
                Background          = new SolidColorBrush(stateBg),
                Child = new TextBlock { Text = stateLbl, FontSize = 10, Foreground = new SolidColorBrush(stateFg) },
            };
            Grid.SetColumn(stateBdr, 4);

            // Col 5 — Accion. "Revertir" salvo en sesiones de Bloatware: un revert de Bloatware
            // no se puede cumplir (no se reinstalan apps), asi que la fila queda como registro
            // informativo sin accion. Placeholder inerte "—" para que la columna no quede vacia.
            UIElement col5;
            if (s.IsBloatwareOnly)
            {
                col5 = new TextBlock
                {
                    Text                = "—",
                    FontSize            = 12,
                    Foreground          = BrushGray,
                    VerticalAlignment   = VerticalAlignment.Center,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                };
            }
            else
            {
                var revertBtn = new Button
                {
                    Content             = "Revertir",
                    Style               = (Style)FindResource("BtnDanger"),
                    Padding             = new Thickness(10, 4, 10, 4),
                    FontSize            = 11,
                    VerticalAlignment   = VerticalAlignment.Center,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    ToolTip             = $"Revertir sesion del {s.Timestamp}",
                };
                string capturedPath = s.Path;
                revertBtn.Click += async (_, _) => await InvokeRevertSessionAsync(capturedPath);
                col5 = revertBtn;
            }
            Grid.SetColumn(col5, 5);

            grid.Children.Add(tsTxt);
            grid.Children.Add(presetBdr);
            grid.Children.Add(actTxt);
            grid.Children.Add(mbTxt);
            grid.Children.Add(stateBdr);
            grid.Children.Add(col5);

            rowBdr.Child = grid;
            icHistory.Items.Add(rowBdr);
        }
    }

    // Mirror de Update-HistoryStats del PS1: rellena los 4 cards.
    private void UpdateHistoryStats(HistoryStats? stats)
    {
        if (stats == null)
        {
            lblHistTotalSessions.Text  = "0";
            lblHistTotalMB.Text        = "0";
            lblHistAvgImprovement.Text = "--";
            lblHistDaysSince.Text      = "--";
            return;
        }
        lblHistTotalSessions.Text  = $"{stats.TotalSessions}";
        lblHistTotalMB.Text        = $"{stats.TotalFreedMb}";
        string sign = stats.AvgImprovement >= 0 ? "+" : "";
        lblHistAvgImprovement.Text = $"{sign}{stats.AvgImprovement}";
        lblHistDaysSince.Text      = $"{stats.DaysSince}";
    }

    // Mirror de Render-ScoreHistory del PS1: mini grafico de barras (8 ultimas,
    // de mas antigua a reciente) en el Canvas icScoreHistory.
    private void RenderScoreHistory(IReadOnlyList<SessionHistoryEntry> history)
    {
        icScoreHistory.Children.Clear();

        if (history.Count == 0)
        {
            var ph = new TextBlock
            {
                Text              = "Sin datos de sesiones aun",
                FontSize          = 11,
                Foreground        = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            icScoreHistory.Children.Add(ph);
            return;
        }

        const int maxH = 56;
        int take = Math.Min(8, history.Count);
        // Tomar las `take` mas recientes (history es descendente) y revertir
        var sessions = history.Take(take).Reverse().ToList();

        double canvasW = icScoreHistory.ActualWidth;
        if (canvasW < 10) canvasW = 320;
        const int gap = 6;
        int barWidth = Math.Min(28, Math.Max(8, (int)((canvasW - (take - 1) * gap) / take)));
        int totalW   = take * barWidth + (take - 1) * gap;
        int xOffset  = Math.Max(0, (int)((canvasW - totalW) / 2));

        for (int i = 0; i < sessions.Count; i++)
        {
            int score = Math.Max(0, Math.Min(100, sessions[i].ScoreAfter));
            int barH  = Math.Max(2, score * maxH / 100);
            int barX  = xOffset + i * (barWidth + gap);

            var track = new Border
            {
                Width        = barWidth,
                Height       = maxH,
                CornerRadius = new CornerRadius(2),
                Background   = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            };
            Canvas.SetLeft(track, barX);
            Canvas.SetBottom(track, 0);
            icScoreHistory.Children.Add(track);

            var barColor = score >= 75 ? BrushGreen : score >= 45 ? BrushYellow : BrushRed;
            var bar = new Border
            {
                Width        = barWidth,
                Height       = barH,
                CornerRadius = new CornerRadius(2, 2, 0, 0),
                Background   = barColor,
            };
            Canvas.SetLeft(bar, barX);
            Canvas.SetBottom(bar, 0);
            icScoreHistory.Children.Add(bar);
        }
    }

    // Mirror del Add_Click de btnOpenBackupFolder del PS1.
    private void OpenBackupFolder()
    {
        try
        {
            string root = App.Settings.Current.BackupRoot;
            if (!Directory.Exists(root)) Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo("explorer.exe", root) { UseShellExecute = true });
        }
        catch { }
    }

    // Mirror del Add_Click de btnRevertLast del PS1.
    private async Task RevertLastSessionAsync()
    {
        var sessions = await Task.Run(() => App.Backup.GetBackupSessions());
        if (sessions.Count == 0)
        {
            System.Windows.MessageBox.Show(
                "No hay sesiones de backup guardadas.",
                "WinBoost - Historial",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Prompt 69: "Revertir ultima sesion" apunta a la mas reciente. Si esa es una sesion
        // de Bloatware (solo bloatware_removed.json) no se puede revertir -- no se reinstalan
        // apps. Avisar honestamente en vez de mandarla a InvokeRevertSessionAsync, donde el
        // dialogo de confirmacion prometeria restaurar "registro, servicios y red" y el guard
        // de RestoreSession terminaria en "Restauracion con errores".
        if (sessions[0].IsBloatwareOnly)
        {
            System.Windows.MessageBox.Show(
                "La ultima sesion es un registro de desinstalacion de Bloatware.\n\n" +
                "Las apps desinstaladas no se pueden reinstalar automaticamente desde WinBoost, " +
                "asi que esa sesion no se puede revertir.",
                "WinBoost - Historial",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await InvokeRevertSessionAsync(sessions[0].Path);
    }

    // Mirror de Invoke-RevertSession del PS1.
    private async Task InvokeRevertSessionAsync(string sessionPath)
    {
        // Gate Pro: revertir sesion (5.1)
        if (LockProFeature("Revertir sesion")) return;

        string folderName = Path.GetFileName(sessionPath.TrimEnd('\\'));

        var confirm = System.Windows.MessageBox.Show(
            $"Vas a revertir la sesion:\n{folderName}\n\n" +
            "Esto restaurara los valores de registro, servicios y red al estado anterior a esa optimizacion.\n\n" +
            "Continuar?",
            "WinBoost - Revertir sesion",
            MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        btnRevertLast.IsEnabled     = false;
        btnRefreshHistory.IsEnabled = false;
        icHistory.IsEnabled         = false;
        rtbRestoreLog.Document.Blocks.Clear();

        bool ok = await Task.Run(() =>
            App.Backup.RestoreSession(sessionPath,
                (msg, type) => Dispatcher.Invoke(() => WriteRestoreLog(msg, type))));

        btnRevertLast.IsEnabled     = true;
        btnRefreshHistory.IsEnabled = true;
        icHistory.IsEnabled         = true;

        System.Windows.MessageBox.Show(
            ok
                ? "Sesion revertida correctamente.\n\nReinicia el equipo para que todos los cambios tomen efecto."
                : "La restauracion termino con algunos errores.\n\nRevisa el log de restauracion para ver los detalles.",
            ok ? "WinBoost - Restauracion completada" : "WinBoost - Restauracion con errores",
            MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // Mirror de Write-RestoreLog del PS1: logger dedicado a rtbRestoreLog.
    private void WriteRestoreLog(string msg, string type = "info")
    {
        var (colorHex, label) = type switch
        {
            "ok"   => (Color.FromRgb(0x22, 0xC5, 0x5E), "  OK   "),
            "err"  => (Color.FromRgb(0xEF, 0x44, 0x44), "  !!   "),
            "skip" => (Color.FromRgb(0x66, 0x66, 0x66), "  --   "),
            "head" => (Color.FromRgb(0x00, 0xC8, 0xFF), " ====  "),
            "info" => (Color.FromRgb(0xF5, 0x9E, 0x0B), "  >>   "),
            _      => (Color.FromRgb(0x88, 0x88, 0x88), "  >>   "),
        };

        var brush = new SolidColorBrush(colorHex);
        var para  = new System.Windows.Documents.Paragraph { Margin = new Thickness(0) };
        para.Inlines.Add(new System.Windows.Documents.Run($"{DateTime.Now:HH:mm:ss}{label}{msg}")
        {
            Foreground = brush,
        });
        rtbRestoreLog.Document.Blocks.Add(para);
        restoreLogScroll.ScrollToEnd();

        lblRestoreLog.Text       = msg[..Math.Min(msg.Length, 55)];
        lblRestoreLog.Foreground = brush;
        badgeRestoreStatus.Background = new SolidColorBrush(type switch
        {
            "err" => Color.FromRgb(0x2A, 0x0A, 0x0A),
            "ok"  => Color.FromRgb(0x0A, 0x2A, 0x0A),
            _     => Color.FromRgb(0x1A, 0x1A, 0x1A),
        });
    }

    // ── Consola: exportar log a .txt ─────────────────────────────────────────

    // Mirror del Add_Click de btnExportLog del PS1: vuelca el texto de la consola a
    // Documentos\WinBoost_Log_<fecha>.txt (UTF-8) y avisa por MessageBox.
    private void ExportConsoleLog()
    {
        try
        {
            var range = new System.Windows.Documents.TextRange(
                rtbLog.Document.ContentStart, rtbLog.Document.ContentEnd);
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string ts   = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            string outFile = System.IO.Path.Combine(docs, $"WinBoost_Log_{ts}.txt");
            System.IO.File.WriteAllText(outFile, range.Text, new System.Text.UTF8Encoding(false));
            lblLogStatus.Text = "Log exportado";
            System.Windows.MessageBox.Show($"Log exportado a:\n{outFile}",
                "WinBoost", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Error al exportar: {ex.Message}",
                "WinBoost - Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Licencias (5.1, modulos 12B/12C) ─────────────────────────────────────
    // El trial gratuito de 14 dias se elimino en el prompt 82. IsPro solo es true con
    // una licencia Pro real; sin licencia -> Free. Los features protegidos por
    // LockProFeature no cambiaron (Desinstalar bloatware, Mantenimiento automatico,
    // Revertir sesion) -- que MAS gatear para Free queda pendiente (ver PENDIENTES.md).

    // Init en background: HWID + estado de licencia fuera del hilo UI.
    private async Task InitLicenseAsync()
    {
        await Task.Run(() => App.License.RefreshFromStored());
        lblHardwareID.Text = App.License.GetHardwareId();
        UpdateLicenseBadge();
    }

    // Mirror de Lock-ProFeature: bloquea (true) si no hay licencia Pro.
    private bool LockProFeature(string featureName = "")
    {
        if (App.License.IsPro) return false;

        string baseName = string.IsNullOrEmpty(featureName) ? "Esta funcion" : featureName;
        System.Windows.MessageBox.Show(
            $"{baseName} es exclusiva de la licencia Pro.\n\n" +
            "Activa tu licencia en la pestaña Licencia para usarla.",
            "WinBoost - Funcion Pro",
            MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    // Badge de licencia junto al wordmark del sidebar + texto de estado en la pestaña
    // Licencia. Dos estados: Pro / Free.
    private void UpdateLicenseBadge()
    {
        var lic = App.License;
        badgeLicenseFree.Visibility = Visibility.Collapsed;
        badgeLicensePro.Visibility  = Visibility.Collapsed;

        if (lic.IsPro)
        {
            badgeLicensePro.Visibility = Visibility.Visible;
            lblLicenseStatus.Text       = "WinBoost PRO activado";
            lblLicenseStatus.Foreground = BrushYellow;
        }
        else
        {
            badgeLicenseFree.Visibility = Visibility.Visible;
            lblLicenseStatus.Text       = "Version gratuita activa";
            lblLicenseStatus.Foreground = BrushLicFree;
        }
    }

    // Mirror del btnCopyHWID: copia el HWID y muestra "Copiado" por 1.5s.
    private void CopyHardwareId()
    {
        try { System.Windows.Clipboard.SetText(lblHardwareID.Text); } catch { }
        btnCopyHWID.Content = "Copiado";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        timer.Tick += (_, _) => { btnCopyHWID.Content = "Copiar"; timer.Stop(); };
        timer.Start();
    }

    // Mirror del btnActivateLicense: valida y persiste la clave Pro.
    private void ActivateLicense()
    {
        string key = txtLicenseKey.Text.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            lblActivationResult.Text       = "Pega tu clave de activacion.";
            lblActivationResult.Foreground = BrushYellow;
            return;
        }

        // Licencia Pro (firma RSA Base64, hardware-bound)
        if (App.License.ActivatePro(key))
        {
            UpdateLicenseBadge();
            lblActivationResult.Text       = "Activacion exitosa. Bienvenido a WinBoost PRO.";
            lblActivationResult.Foreground = BrushGreen;
        }
        else
        {
            lblActivationResult.Text       = "Clave invalida o generada para otro equipo. Pega la clave exactamente como la recibiste.";
            lblActivationResult.Foreground = BrushRed;
        }
    }

    // Mirror del btnGetLicense: LICENSE_BUY_URL vacio -> aviso de contacto a soporte.
    private void GetLicense()
    {
        System.Windows.MessageBox.Show(
            "Contacta al soporte para obtener tu licencia Pro.",
            "WinBoost PRO", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ── Auto-updater (5.3, modulo 14) ────────────────────────────────────────

    private bool _updating = false;

    // Mirror de Check-ForUpdates: consulta version.json y muestra el badge si hay
    // version nueva. En chequeo manual avisa tambien cuando ya esta actualizado.
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (manual) btnCheckUpdatesSettings.IsEnabled = false;
        try
        {
            var meta = await App.Updater.CheckAsync();
            if (meta != null)
            {
                lblUpdateBadge.Text     = $"v{meta.Version} disponible";
                badgeUpdate.Visibility  = Visibility.Visible;
                if (manual) OnUpdateBadgeClick();
            }
            else if (manual)
            {
                System.Windows.MessageBox.Show(
                    $"Estas usando la ultima version (v{App.Version}).",
                    "WinBoost - Actualizaciones",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            if (manual) btnCheckUpdatesSettings.IsEnabled = true;
        }
    }

    // Mirror del click en badgeUpdate: muestra el changelog y procesa la accion.
    private void OnUpdateBadgeClick()
    {
        var meta = App.Updater.Latest;
        if (meta == null) return;

        var dlg = new ChangelogDialog(meta.Version, App.Version, meta.Changelog,
            downloadAvailable: !string.IsNullOrWhiteSpace(meta.DownloadUrl)) { Owner = this };
        dlg.ShowDialog();

        switch (dlg.Result)
        {
            case ChangelogResult.Download:
                _ = DownloadAndApplyAsync(meta);
                break;
        }
    }

    // Mirror de Start-UpdateDownload + Apply-Update: descarga con progreso en el
    // footer, verifica SHA256 y aplica. No bloquea el hilo UI.
    private async Task DownloadAndApplyAsync(UpdateMeta meta)
    {
        if (_updating) return;
        if (string.IsNullOrWhiteSpace(meta.DownloadUrl))
        {
            System.Windows.MessageBox.Show(
                "No hay URL de descarga disponible.\nDescarga manualmente desde GitHub.",
                "WinBoost - Actualizacion", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenUrl(meta.ReleaseUrl);
            return;
        }

        _updating = true;
        // Prompt 66: se saco el SetActiveNav(0) que habia aca ("mostrar footer con la
        // progressBar") -- footerBar (del tab Optimizar clasico, ya retirado) no tenia ninguna
        // progressBar real desde el fix 28.3 (App.Progress apunta solo a progressBarConsole, en
        // el overlay de Consola); confirmado que este llamado ya no cumplia ninguna funcion antes
        // de sacarlo.
        App.Progress.Set(0, $"Iniciando descarga de v{meta.Version}...");

        string? dlFile;
        try
        {
            var progress = new Progress<int>(p =>
                App.Progress.Set(p, $"Descargando v{meta.Version}..."));
            dlFile = await App.Updater.DownloadAsync(meta, progress, CancellationToken.None);
        }
        catch (Exception ex)
        {
            App.Progress.Set(0, $"Error en la descarga: {ex.Message}");
            _updating = false;
            return;
        }

        if (dlFile == null)
        {
            App.Progress.Set(0, "Error en la descarga.");
            _updating = false;
            return;
        }

        App.Progress.Set(100, "Verificando integridad SHA256...");

        if (!File.Exists(dlFile))
        {
            System.Windows.MessageBox.Show(
                "La actualizacion se descargo pero el archivo no esta disponible. Es posible que el antivirus lo haya puesto en cuarentena. Se abrira la pagina del release para descargarla manualmente.",
                "WinBoost - Actualizacion", MessageBoxButton.OK, MessageBoxImage.Warning);
            OpenUrl(meta.ReleaseUrl);
            App.Progress.Set(0, "Actualizacion cancelada.");
            _updating = false;
            return;
        }
        if (string.IsNullOrWhiteSpace(meta.Sha256))
        {
            System.Windows.MessageBox.Show(
                "No se puede verificar la integridad de la actualizacion porque falta el hash. Por seguridad no se instalara. Descargala manualmente desde GitHub.",
                "WinBoost - Actualizacion", MessageBoxButton.OK, MessageBoxImage.Warning);
            OpenUrl(meta.ReleaseUrl);
            App.Progress.Set(0, "Actualizacion cancelada.");
            _updating = false;
            return;
        }
        if (!await Task.Run(() => UpdateService.VerifySha256(dlFile, meta.Sha256)))
        {
            System.Windows.MessageBox.Show(
                "La verificacion de la actualizacion fallo: el archivo no coincide con el esperado. Por seguridad no se instalara.",
                "WinBoost - Actualizacion", MessageBoxButton.OK, MessageBoxImage.Error);
            App.Progress.Set(0, "Error: verificacion de integridad fallida.");
            _updating = false;
            return;
        }

        App.Progress.Set(100, "Aplicando actualizacion...");

        bool launched = App.Updater.ApplyUpdate(dlFile);
        if (!launched)
        {
            // Modo desarrollo: no se aplica automaticamente, se abre el release.
            System.Windows.MessageBox.Show(
                "Actualizacion descargada. En modo desarrollo no se aplica automaticamente. Se abrira la pagina del release.",
                "WinBoost - Actualizacion", MessageBoxButton.OK, MessageBoxImage.Information);
            OpenUrl(meta.ReleaseUrl);
            App.Progress.Set(0, "Listo");
            _updating = false;
            return;
        }

        App.Progress.Set(100, "Cerrando para instalar la actualizacion...");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        timer.Tick += (_, _) => { timer.Stop(); Close(); };
        timer.Start();
    }

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    // Prompt 56: la pestana Tuning Avanzado (Scheduler CPU / HAGS / Politica termica, 3
    // ui:ToggleSwitch de 16B) se retiro completa. Los 3 controles + su logica Update*Ui/Set*
    // migraron a la seccion Tweaks (TweakRegistry.cs: tweaks "Win32PrioritySep", "HAGS",
    // "PoliticaTermica"), reusando BuildTweakCard/UpdateTweakCardUi genericos en vez de UI a
    // mano por control.

    // ── Tweaks (piloto Fase A, 38_fase_a_registro_tweaks_piloto.txt) ─────────────────────────
    // Mismo patron que Tuning Avanzado (ToggleSwitch IsChecked bool?, Checked/Unchecked, flag
    // _tweaksSyncing) pero data-driven desde App.Tweaks.All en vez de 3 switches fijos en XAML:
    // las cards se generan en codigo para no tener que duplicar bloques XAML por tweak cuando la
    // Fase B escale esto a ~25.

    // Fase C, Paso 1: excluye Categoria=="Red" -- esos tweaks (Nagle, TCP, + DisableIPv6 nuevo) se
    // mudaron al panel Network (LoadNetworkTabAsync), misma definicion, solo cambia donde se
    // renderiza la card. _tweakCardRefs.Clear() se saco a proposito: el dict ahora es compartido
    // entre dos paneles con carga lazy independiente (Tweaks y Network) -- si el usuario abre
    // Network primero y Tweaks despues, un Clear() aca borraria las referencias de las cards de
    // Network ya construidas, dejando sus toggles sin efecto (UpdateTweakCardUi no encontraria su
    // entrada). No hace falta: cada Id es unico en todo el registro, y _xLoaded ya evita que este
    // metodo corra mas de una vez, asi que nunca hay nada viejo que limpiar.
    // Prompt 102: el tab pasa de una lista plana de cards anchas a SECCIONES por categoria, cada
    // una con encabezado (icono, nombre, contador y barra segmentada) y una grilla de 4 columnas
    // de cards compactas. El orden de secciones es fijo: Rendimiento, Privacidad, Segundo plano.
    private static readonly (string Cat, string Glifo, string Fuente, string Hex)[] TweakCatVisual =
    [
        // Los tres colores y dos de los tres glifos son EXACTAMENTE los que ya usan las cards de
        // Salud del Home (MainWindow.xaml): verde de Rendimiento, ambar de Privacidad y el violeta
        // de Servicios, que es la card de Home mas cercana en contenido a "Segundo plano" (y de
        // hecho la mayoria de sus tweaks son servicios). No se invento ningun color nuevo.
        (TweakCategoria.Rendimiento,  "⚡", "Segoe UI Symbol",   "#22C55E"),
        (TweakCategoria.Privacidad,   "", "Segoe MDL2 Assets", "#F59E0B"),
        (TweakCategoria.SegundoPlano, "⚙", "Segoe UI Symbol",   "#A855F7"),
    ];

    private void ScrollToTweakSection(string categoria)
    {
        if (_tweakSections.TryGetValue(categoria, out var seccion)) seccion.BringIntoView();
    }

    private async Task LoadTweaksTabAsync()
    {
        // Prompt 106: los tres botones de accion en masa arrancan apagados y los enciende el
        // UpdateTweaksHeaderCounters del final. Deciden que hacer mirando _lastKnownTweakState, que
        // hasta que termine el barrido esta vacio: con los botones vivos, un click en esa ventana
        // de ~100 ms armaria el lote sobre estados que todavia no se leyeron.
        btnTwkApplyRecom.IsEnabled = false;
        btnTwkApplyAll.IsEnabled   = false;
        btnTwkResetAll.IsEnabled   = false;

        pnlTweaks.Children.Clear();
        _tweakSections.Clear();
        // Simetrico con _tweakSections: si algun dia se agrega un boton de refrescar el tab o un
        // reintento del barrido, dejar estos refs vivos apuntaria a controles ya sacados del arbol.
        _tweakSectionRefs.Clear();

        var tweaks = App.Tweaks.All.Where(t => t.Categoria != TweakCategoria.Red).ToList();

        foreach (var (cat, glifo, fuente, hex) in TweakCatVisual)
        {
            var deCat = tweaks.Where(t => t.Categoria == cat).ToList();
            if (deCat.Count == 0) continue;

            var seccion = BuildTweakSection(cat, glifo, fuente, hex, deCat);
            _tweakSections[cat] = seccion;
            pnlTweaks.Children.Add(seccion);
        }

        // Prompt 102: barrido en PARALELO, reusando el patron de UpdateActiveTweaksCardAsync (Home)
        // en vez del foreach con await de antes. Medido sobre esta maquina (12 nucleos), los 24
        // tweaks del tab: 592 ms secuencial contra 116 ms en paralelo en frio (x5,1), y 208 contra
        // 108 ms en caliente. Los que dominan son los que lanzan un proceso externo (Power ~103 ms
        // via powercfg, HPET ~51 ms via bcdedit): secuencialmente se suman, en paralelo se solapan.
        //
        // Cada lectura va envuelta en su PROPIO try/catch, no una sola envoltura alrededor del
        // WhenAll: con Task.WhenAll una unica excepcion aborta el conjunto y dejaria las 24 cards
        // sin sincronizar (peor que el foreach de antes, que al menos dejaba sincronizadas las
        // anteriores). null = esa lectura fallo.
        //
        // Task.WhenAll PRESERVA EL ORDEN de entrada en el array de resultados, independientemente
        // del orden en que terminen las tareas, asi que el pareo indice->card es exacto. Igual se
        // usa el Id del propio def para indexar la card, que no depende del orden en absoluto.
        // Durante el barrido inicial se saltea el recalculo por card (UpdateTweakCardUi lo hace en
        // cada llamada): serian 24 recalculos redundantes rearmando las 3 barras cada vez. Se hace
        // uno solo al final.
        // try/finally y no dos asignaciones en linea recta: UpdateTweakCardUi escribe IsChecked, y
        // eso dispara sincronicamente el handler Checked del toggle. Si algo de esa cadena tirara,
        // el flag quedaria en true de por vida y la guarda de UpdateTweakCardUi ("_tweaksLoaded &&
        // !_tweaksSweeping") seria falsa para siempre: los contadores de la cabecera se congelarian
        // en silencio hasta reiniciar la app.
        _tweaksSweeping = true;
        try
        {
            var estados = await Task.WhenAll(tweaks.Select(async t =>
            {
                try { return await t.LeerEstadoAsync(); }
                catch { return (TweakStatus?)null; }
            }));

            for (int i = 0; i < tweaks.Count; i++)
            {
                if (estados[i] is { } st) UpdateTweakCardUi(tweaks[i].Id, st);
                else                      MarkTweakCardUnreadable(tweaks[i].Id);
            }
        }
        finally { _tweaksSweeping = false; }

        UpdateTweaksHeaderCounters();
    }

    // Una lectura fallida NO puede reportarse como NoAplicable: UpdateTweakCardUi deshabilita el
    // toggle en ese estado, y dejaria al usuario sin poder tocar un tweak que si soporta solo
    // porque un powercfg tardo de mas. Se deja el toggle habilitado y se dice la verdad en el
    // estado. Tampoco se escribe _lastKnownTweakState: un estado que no se pudo leer no debe
    // ensuciar el contador de tweaks activos del Home.
    private void MarkTweakCardUnreadable(string id)
    {
        if (!_tweakCardRefs.TryGetValue(id, out var refs)) return;
        refs.Status.Text       = "No se pudo leer el estado. Reabri la app para reintentar.";
        refs.Status.Foreground = BrushYellow;

        // Ademas se DESHABILITA el toggle. Un ToggleSwitch recien construido arranca en
        // IsChecked=false: si la lectura fallo sobre un tweak que en realidad estaba ON, dejarlo
        // habilitado le muestra al usuario un "No aplicado" falso y accionable. Y aplicar un tweak
        // que ya estaba aplicado no es inocuo: los Aplicar capturan el original con
        // "if (!HasEntry(id))", asi que guardarian el valor YA tweakeado como si fuera el original
        // del usuario, y el revert futuro no volveria a ningun lado. Mejor un control inerte con el
        // motivo a la vista que uno que invita a corromper el respaldo.
        refs.Switch.IsEnabled = false;
    }

    // Encabezado de seccion + grilla de 4 columnas. La grilla es un UniformGrid: reparte el ancho
    // en 4 columnas iguales y, como las cards tienen alto fijo, todas las filas quedan parejas sin
    // tener que declarar RowDefinitions.
    private Border BuildTweakSection(string cat, string glifo, string fuente, string hex,
                                     List<TweakDefinition> defs)
    {
        var color = BrushFromHex(hex);

        var titulo = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titulo.Children.Add(new TextBlock
        {
            Text = glifo, FontFamily = new System.Windows.Media.FontFamily(fuente), FontSize = 14,
            Foreground = color, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
        });
        titulo.Children.Add(new TextBlock
        {
            Text = cat.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("BrushFg1"), VerticalAlignment = VerticalAlignment.Center,
        });

        var contador = new TextBlock
        {
            FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("BrushFgMuted"), Margin = new Thickness(10, 0, 0, 0),
        };
        var barra = new Grid { Width = 120, Height = 5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        _tweakSectionRefs[cat] = (contador, barra, color);

        var cabecera = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        cabecera.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cabecera.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        cabecera.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(titulo, 0);
        Grid.SetColumn(contador, 1);
        Grid.SetColumn(barra, 2);
        barra.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        cabecera.Children.Add(titulo);
        cabecera.Children.Add(contador);
        cabecera.Children.Add(barra);

        var grilla = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4 };
        foreach (var def in defs) grilla.Children.Add(BuildCompactTweakCard(def, glifo, fuente, hex));

        var cuerpo = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        cuerpo.Children.Add(cabecera);
        cuerpo.Children.Add(grilla);

        return new Border { Child = cuerpo };
    }

    // Card COMPACTA del tab Tweaks: 76 px de alto fijo. Convive con BuildTweakCard, que sigue
    // siendo la card ancha del tab Network -- se separan a proposito en vez de parametrizar una
    // sola: Network es una lista vertical con descripcion, Tweaks es una grilla sin ella.
    // Las dos comparten _tweakCardRefs y UpdateTweakCardUi, que es lo que importa.
    //
    // Alto: padding 8+8 = 16, contenido 60. Nombre de hasta 2 lineas a 11,5 px = ~31, separacion 6,
    // fila de estado/toggle = 20 (el ToggleSwitch de WPF-UI 4.3.0 mide 20 px de alto, medido en
    // runtime). 31 + 6 + 20 = 57 <= 60. Entra.
    // Ancho: la columna mide ~236 px; sin OnContent/OffContent el toggle baja de 96 a 40 px de
    // ancho (tambien medido), y ademas esas etiquetas duplicaban el texto de estado que ya esta a
    // la izquierda.
    private Border BuildCompactTweakCard(TweakDefinition def, string glifo, string fuente, string hex)
    {
        var toggle = new Wpf.Ui.Controls.ToggleSwitch { VerticalAlignment = VerticalAlignment.Center };

        // TextTrimming + ToolTip auto-vinculado al propio Text: los cuatro escritores del estado
        // (UpdateTweakCardUi, ApplyTweakAsync, RevertTweakAsync, ResetTweakToDefaultAsync) producen
        // frases de hasta ~133 caracteres, y ApplyTweak/ResetTweak ademas concatenan el aviso de
        // reinicio. En una card de alto fijo eso se clipearia en silencio; asi se recorta a una
        // linea y el texto completo queda a un hover, sin tocar ninguno de los cuatro escritores.
        var status = new TextBlock
        {
            FontSize          = 10.5,
            TextTrimming      = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        status.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = status });

        // Prompt 104: "Restablecer a default de Windows" se MUDO a la ficha de detalle. En el 102
        // habia quedado aca como un boton de 10 px con un glifo y el aviso de ~200 caracteres
        // escondido en un ToolTip -- la unica forma de meterlo en una card de 76 px. En la ficha
        // hay lugar para el aviso completo a la vista, que es lo que esa accion necesita: no
        // restaura lo que el usuario tenia, escribe el valor de fabrica de Windows. La card queda
        // mas limpia y el pie de la ficha se hace cargo. La card ANCHA del tab Network NO cambia:
        // sigue con su panel de reset propio, porque Network no tiene ficha.
        //
        // Por eso ResetPanel va en null aca: UpdateTweakCardUi ya lo tenia contemplado (todas sus
        // ramas lo consultan con "is not null"), y la visibilidad de la version de la ficha la
        // decide RenderTweakDetailEstado con las MISMAS tres condiciones de siempre (lo soporta +
        // esta On + no hay Original capturado).
        _tweakCardRefs[def.Id] = (toggle, status, null);

        toggle.Checked   += async (_, _) => { if (!_tweaksSyncing) await ApplyTweakAsync(def); };
        toggle.Unchecked += async (_, _) => { if (!_tweaksSyncing) await RevertTweakAsync(def); };

        // Nombre: hasta 2 lineas, recorte con puntos suspensivos y el nombre completo en tooltip.
        var nombre = new TextBlock
        {
            Text         = def.Nombre,
            FontSize     = 11.5,
            FontWeight   = FontWeights.SemiBold,
            Foreground   = (Brush)FindResource("BrushFg1"),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            // WPF no tiene MaxLines (eso es de WinUI): las dos lineas se consiguen fijando el alto
            // a 2 x LineHeight con LineStackingStrategy.BlockLineHeight. Con TextTrimming, la
            // segunda linea se corta con puntos suspensivos y el nombre completo queda en el
            // ToolTip. El alto es fijo y no solo tope: asi todas las cards miden igual, entre el
            // nombre en una linea o en dos.
            LineHeight   = 15,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Height       = 30,
            ToolTip      = def.Nombre,
        };

        // Marca de reinicio corta y discreta, en vez del bloque de texto fijo de la card ancha.
        var filaNombre = new Grid();
        filaNombre.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filaNombre.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filaNombre.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(nombre, 1);
        filaNombre.Children.Add(nombre);

        // Prompt 106: marca de recomendado. Un punto del color de acento, no otra etiqueta de
        // texto: en una card de 76 px el renglon del nombre ya comparte lugar con el badge de
        // REINICIO, y dos etiquetas dejarian el nombre en un hilo. El significado va en el ToolTip
        // y, completo, en la ficha.
        if (def.Recomendado)
        {
            var punto = new System.Windows.Shapes.Ellipse
            {
                Width = 6, Height = 6, Fill = BrushBlue,
                VerticalAlignment = VerticalAlignment.Top,
                Margin  = new Thickness(0, 5, 6, 0),
                ToolTip = "Recomendado: efecto real y documentado, riesgo bajo, reversible, y no te "
                        + "saca una funcion que probablemente quieras.",
            };
            Grid.SetColumn(punto, 0);
            filaNombre.Children.Add(punto);
        }
        if (def.RequiereReinicio)
        {
            var badge = new Border
            {
                Background          = (Brush)FindResource("BrushCtrl"),
                CornerRadius        = new CornerRadius(4),
                Padding             = new Thickness(5, 1, 5, 1),
                Margin              = new Thickness(6, 0, 0, 0),
                VerticalAlignment   = VerticalAlignment.Top,
                ToolTip             = "Requiere reiniciar el equipo para tener efecto completo.",
                Child = new TextBlock
                {
                    Text = "REINICIO", FontSize = 8, FontWeight = FontWeights.SemiBold, Foreground = BrushYellow,
                },
            };
            Grid.SetColumn(badge, 2);
            filaNombre.Children.Add(badge);
        }

        var filaEstado = new Grid { VerticalAlignment = VerticalAlignment.Bottom };
        filaEstado.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filaEstado.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(status, 0);
        filaEstado.Children.Add(status);
        Grid.SetColumn(toggle, 1);
        filaEstado.Children.Add(toggle);

        var contenido = new Grid { Margin = new Thickness(10, 8, 10, 8) };
        contenido.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        contenido.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(filaNombre, 0);
        Grid.SetRow(filaEstado, 1);
        contenido.Children.Add(filaNombre);
        contenido.Children.Add(filaEstado);

        // Marca de agua del glifo de la categoria, mismo tratamiento que las cards de Salud del
        // Home: dentro de un Canvas, que reporta tamaño deseado (0,0) -- el TextBlock grande NO
        // participa de la medicion y el alto de 76 px no se mueve.
        var marca = new Canvas { ClipToBounds = true, IsHitTestVisible = false };
        var glifoBg = new TextBlock
        {
            Text       = glifo,
            FontFamily = new System.Windows.Media.FontFamily(fuente),
            FontSize   = 64,
            Foreground = BrushFromHex(hex),
            Opacity    = 0.07,
        };
        Canvas.SetRight(glifoBg, -6);
        Canvas.SetBottom(glifoBg, -20);
        marca.Children.Add(glifoBg);

        var raiz = new Grid();
        raiz.Children.Add(marca);
        raiz.Children.Add(contenido);

        var card = new Border
        {
            Height          = 76,
            Background      = (Brush)FindResource("BrushCard"),
            BorderBrush     = BrushFromHex("#40" + hex.TrimStart('#')),
            BorderThickness = new Thickness(1),
            CornerRadius    = new CornerRadius(8),
            Margin          = new Thickness(0, 0, 12, 12),
            Cursor          = System.Windows.Input.Cursors.Hand,
            Child           = raiz,
        };

        // Prompt 104: la card entera abre la ficha de detalle. No hace falta excluir el toggle a
        // mano: ButtonBase (de la que deriva ToggleSwitch) marca MouseLeftButtonDown/Up como
        // Handled, asi que un click sobre el switch no burbujea hasta aca -- sigue aplicando o
        // revirtiendo al momento, sin abrir nada.
        card.MouseLeftButtonUp += (_, _) => OpenTweakDetail(def);
        return card;
    }

    // Contadores y barras: los de la cabecera (global + 3 chips) y los de los encabezados de
    // seccion. Se recalcula desde _lastKnownTweakState, que UpdateTweakCardUi ya mantiene al dia
    // en cada render de card (carga inicial y cada Aplicar/Revertir): son 24 lecturas de
    // diccionario, sin ningun barrido extra.
    private void UpdateTweaksHeaderCounters()
    {
        var tweaks = App.Tweaks.All.Where(t => t.Categoria != TweakCategoria.Red).ToList();
        int onTotal = tweaks.Count(t => _lastKnownTweakState.TryGetValue(t.Id, out var st) && st == TweakState.On);

        lblTweaksHeaderOn.Text    = $"{onTotal}";
        lblTweaksHeaderTotal.Text = $" / {tweaks.Count}";

        foreach (var (cat, _, _, hex) in TweakCatVisual)
        {
            var deCat = tweaks.Where(t => t.Categoria == cat).ToList();
            int on    = deCat.Count(t => _lastKnownTweakState.TryGetValue(t.Id, out var st) && st == TweakState.On);
            var color = BrushFromHex(hex);

            var (chipLbl, chipSeg) = cat switch
            {
                TweakCategoria.Rendimiento  => (lblTwkChipRend,     segTwkChipRend),
                TweakCategoria.Privacidad   => (lblTwkChipPriv,     segTwkChipPriv),
                _                           => (lblTwkChipSegPlano, segTwkChipSegPlano),
            };
            chipLbl.Text = $"{on}/{deCat.Count}";
            RenderSegmentBar(chipSeg, on, deCat.Count, color);

            if (_tweakSectionRefs.TryGetValue(cat, out var refs))
            {
                refs.Contador.Text = $"{on}/{deCat.Count}";
                RenderSegmentBar(refs.Barra, on, deCat.Count, refs.Color);
            }
        }

        // Prompt 106: los tres botones de accion en masa se recalculan por el mismo embudo. No
        // necesitan disparador propio: este metodo ya corre despues del barrido inicial y despues
        // de cada Aplicar/Revertir, que es exactamente cuando puede cambiar si tienen algo que
        // hacer.
        UpdateTweaksBulkButtons();
    }

    // ══ Ficha de detalle del tab Tweaks (prompt 104) ═══════════════════════════════════════
    // Se abre al hacer clic en una card COMPACTA (solo el tab Tweaks: Network sigue con su card
    // ancha, que ya muestra la descripcion completa y no tiene ficha).
    //
    // Ninguna de las secciones de la ficha depende de un campo que este corte deja vacio:
    // "Que hace" cae en la Descripcion corta de siempre, "Que cambia" sale de la derivacion por
    // codigo (TweakRegistry.DerivarObjetivo) para 18 de los 24 tweaks del tab, y la advertencia
    // simplemente no se dibuja. Con todo vacio la ficha se ve completa, no a medio llenar.
    private TweakDefinition? _tweakDetailDef;

    // ══ Prompt 105: textos de la vuelta atras ══════════════════════════════════════════════
    // Un solo lugar para los dos textos, porque los usan DOS consumidores que tienen que decir
    // exactamente lo mismo: el aviso permanente del pie de la ficha y el dialogo que corta el
    // no-op al intentar revertir. Si divergieran, la app se contradiria a si misma.
    //
    // Redaccion: en español llano, sin culpar al usuario ("ya estaba activado", no "vos lo
    // activaste") y sin minimizar. En el estado 3 la limitacion se dice como lo que es -- de la
    // herramienta, no del equipo.
    private const string TextoVueltaConDefault =
        "Este ajuste ya estaba activado antes de que WinBoost lo tocara, asi que no hay un valor "
      + "anterior guardado al que volver. La unica opcion disponible es escribir el valor de "
      + "fabrica de Windows, que puede no ser el que tenias en este equipo.";

    private const string TextoVueltaSinNada =
        "Este ajuste ya estaba activado antes de que WinBoost lo tocara, asi que no hay un valor "
      + "anterior guardado al que volver. Para este tweak WinBoost tampoco tiene un valor de "
      + "fabrica de Windows confiable: el que se cita como predeterminado cambia entre versiones "
      + "de Windows o depende del equipo, y escribir uno inventado seria peor que no hacer nada. "
      + "No hay forma automatica de deshacerlo: si queres revertirlo, tenes que hacerlo a mano.";

    // Se le suma al texto del estado 3 solo cuando la ficha SI tiene algo que mostrar en "Que
    // cambia" -- si esa seccion esta colapsada, mandarlo a mirarla seria mandarlo a la nada.
    private const string TextoVueltaVerObjetivo =
        " Arriba, en \"Que cambia\", esta el detalle de lo que este tweak toca.";

    // Tiempo relativo en español (prompt 105). Recien es honesto mostrarlo desde este corte: la
    // fecha ya representa la ULTIMA aplicacion vigente y se limpia al revertir, asi que un
    // "hace 3 dias" ya no puede estar contando desde una aplicacion anterior ya deshecha.
    //
    // Sin abreviaturas y sin "hace 0 minutos": por debajo del minuto se dice "recien". El caso de
    // fecha futura (reloj del equipo corrido hacia atras, o zona horaria cambiada) tambien cae en
    // "recien" en vez de imprimir un negativo.
    private static string TiempoRelativo(DateTime cuando)
    {
        var t = DateTime.Now - cuando;
        if (t.TotalMinutes < 1) return "recien";

        if (t.TotalHours < 1)
        {
            int m = (int)t.TotalMinutes;
            return m == 1 ? "hace 1 minuto" : $"hace {m} minutos";
        }
        if (t.TotalDays < 1)
        {
            int h = (int)t.TotalHours;
            return h == 1 ? "hace 1 hora" : $"hace {h} horas";
        }
        if (t.TotalDays < 30)
        {
            int d = (int)t.TotalDays;
            return d == 1 ? "hace 1 dia" : $"hace {d} dias";
        }
        if (t.TotalDays < 365)
        {
            // Meses de 30 dias: es una aproximacion a proposito. La alternativa (contar meses de
            // calendario) daria una precision que el dato no tiene y que a esta escala no aporta.
            int me = (int)(t.TotalDays / 30);
            return me == 1 ? "hace 1 mes" : $"hace {me} meses";
        }
        int a = (int)(t.TotalDays / 365);
        return a == 1 ? "hace 1 año" : $"hace {a} años";
    }

    private void OpenTweakDetail(TweakDefinition def)
    {
        _tweakDetailDef = def;

        // Identidad visual de la categoria: el MISMO glifo, fuente y color que usa la seccion y la
        // marca de agua de la card, para que la ficha se lea como una ampliacion de esa card y no
        // como otra pantalla. Los ?? son defensa: la ficha solo se abre desde el tab Tweaks, cuyas
        // tres categorias estan todas en TweakCatVisual.
        var vis       = TweakCatVisual.FirstOrDefault(v => v.Cat == def.Categoria);
        string glifo  = vis.Glifo  ?? "";
        string fuente = vis.Fuente ?? "Segoe UI Symbol";
        string hex    = vis.Hex    ?? "#00C8FF";
        string rgb    = hex.TrimStart('#');

        // ── 1. Encabezado ──
        lblTwkDetGlifo.Text        = glifo;
        lblTwkDetGlifo.FontFamily  = new System.Windows.Media.FontFamily(fuente);
        lblTwkDetGlifo.Foreground  = BrushFromHex(hex);
        lblTwkDetNombre.Text       = def.Nombre;
        lblTwkDetCat.Text          = def.Categoria.ToUpperInvariant();
        lblTwkDetCat.Foreground    = BrushFromHex(hex);
        brdTwkDetCat.BorderBrush   = BrushFromHex("#40" + rgb);
        brdTwkDetCat.Background    = BrushFromHex("#14" + rgb);
        brdTwkDetReinicio.Visibility = def.RequiereReinicio ? Visibility.Visible : Visibility.Collapsed;
        brdTwkDetRecom.Visibility    = def.Recomendado      ? Visibility.Visible : Visibility.Collapsed;

        // ── 3. Que hace ──
        // Degradado principal del corte: DescripcionLarga esta vacia en los 27, asi que hoy esto
        // muestra siempre la Descripcion corta, que es una frase completa y bien formada. Cuando
        // las tandas de contenido la llenen, la larga la reemplaza sin tocar nada mas.
        lblTwkDetQueHace.Text = string.IsNullOrWhiteSpace(def.DescripcionLarga)
            ? def.Descripcion
            : def.DescripcionLarga!;

        // ── 4. Que cambia ──
        var    objetivo = TweakRegistry.DerivarObjetivo(def);
        string? manual  = string.IsNullOrWhiteSpace(def.ObjetivoTecnicoManual) ? null : def.ObjetivoTecnicoManual;

        pnlTwkDetObjetivo.Children.Clear();
        if (objetivo is not null)
        {
            bool esReg = objetivo.Tipo == TweakRegistry.ObjetivoTipo.Registro;
            lblTwkDetObjetivoTipo.Text       = esReg
                ? "Valores del Registro de Windows que escribe:"
                : "Servicios de Windows que deshabilita:";
            lblTwkDetObjetivoTipo.FontSize   = 11;
            lblTwkDetObjetivoTipo.Foreground = (Brush)FindResource("BrushFgMuted");
            foreach (var it in objetivo.Items)
                pnlTwkDetObjetivo.Children.Add(BuildTweakDetailObjetivoRow(it.Que, it.Valor, esReg));
        }
        else if (manual is not null)
        {
            // Familia imperativa: no hay nada declarativo que leer, el texto lo escribe una tanda
            // posterior en ObjetivoTecnicoManual.
            lblTwkDetObjetivoTipo.Text       = manual;
            lblTwkDetObjetivoTipo.FontSize   = 12;
            lblTwkDetObjetivoTipo.Foreground = (Brush)FindResource("BrushFg2");
        }

        // Sin objetivo tecnico de ninguna de las dos fuentes, la seccion ENTERA se colapsa: un
        // encabezado "QUE CAMBIA" seguido de nada seria peor que no tenerlo.
        pnlTwkDetQueCambia.Visibility = objetivo is not null || manual is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        lblTwkDetReinicioNota.Visibility = def.RequiereReinicio ? Visibility.Visible : Visibility.Collapsed;

        // Bloque Original / Resultante. null = WinBoost nunca capturo un original para este tweak
        // (ver PREGUNTA 1 del prompt 104): por ahora el bloque simplemente no se muestra, sin texto
        // explicativo.
        // (el bloque Original / Resultante lo dibuja RenderTweakDetailEstado, unas lineas mas
        // abajo: se recalcula en cada cambio de estado, no solo al abrir)

        // ── 5. Advertencia ──
        if (string.IsNullOrWhiteSpace(def.Advertencia))
        {
            brdTwkDetAdvertencia.Visibility = Visibility.Collapsed;
        }
        else
        {
            lblTwkDetAdvertencia.Text       = def.Advertencia!;
            brdTwkDetAdvertencia.Visibility = Visibility.Visible;
        }

        // ── 2. Barra de estado: se ENLAZA al texto de estado de la card ──
        // Los cuatro escritores del estado (UpdateTweakCardUi, ApplyTweakAsync, RevertTweakAsync,
        // ResetTweakToDefaultAsync) escriben todos en el TextBlock de la card, y con la ficha
        // abierta la card queda tapada por el scrim. Sin esto, tocar el toggle de la ficha en un
        // tweak sin Original capturado dejaria al usuario viendo como el switch vuelve solo a On
        // sin ninguna explicacion (el "No se revirtio: WinBoost no tiene un valor original
        // guardado..." de RevertTweakAsync quedaria escrito detras de la ficha). Un Binding en vez
        // de copiar el texto: asi la ficha sigue TODOS los mensajes futuros de esos cuatro sin
        // tocar ninguno de ellos, incluidos los de error.
        if (_tweakCardRefs.TryGetValue(def.Id, out var cardRefs))
        {
            lblTwkDetEstado.SetBinding(TextBlock.TextProperty,
                new System.Windows.Data.Binding("Text") { Source = cardRefs.Status });
            lblTwkDetEstado.SetBinding(TextBlock.ForegroundProperty,
                new System.Windows.Data.Binding("Foreground") { Source = cardRefs.Status });
        }
        else
        {
            // Defensa: en el tab Tweaks la card siempre existe antes que la ficha.
            System.Windows.Data.BindingOperations.ClearBinding(lblTwkDetEstado, TextBlock.TextProperty);
            System.Windows.Data.BindingOperations.ClearBinding(lblTwkDetEstado, TextBlock.ForegroundProperty);
            lblTwkDetEstado.Text = "";
        }

        // ── 2 (color) y 6. Tinte de la barra y pie ──
        RenderTweakDetailEstado();

        tweakDetailOverlay.Visibility = Visibility.Visible;
    }

    // Bloque Original / Resultante. Se recalcula en cada render de estado y no solo al abrir la
    // ficha: aplicar un tweak es justo el momento en que AplicarAsync captura el original por
    // primera vez, asi que este bloque pasa de no existir a existir en ese mismo instante. Si solo
    // se dibujara al abrir, el usuario que aplica desde la ficha no lo veria hasta cerrarla y
    // volver a abrirla.
    private void RenderTweakDetailComparacion(TweakDefinition def)
    {
        var comp = TweakRegistry.CompararOriginal(def);
        pnlTwkDetComparacionFilas.Children.Clear();

        // null = no hay Original capturado (WinBoost nunca aplico este tweak desde esta seccion).
        // Ver PREGUNTA 1 del prompt 104: por ahora el bloque simplemente no se muestra, neutro y
        // sin texto explicativo.
        if (comp is null)
        {
            pnlTwkDetComparacion.Visibility = Visibility.Collapsed;
            return;
        }

        if (comp.NoFormateable is string motivo)
            pnlTwkDetComparacionFilas.Children.Add(new TextBlock
            {
                Text = motivo, FontSize = 11, Foreground = BrushYellow, TextWrapping = TextWrapping.Wrap,
            });
        else
            foreach (var f in comp.Filas)
                pnlTwkDetComparacionFilas.Children.Add(BuildTweakDetailComparacionRow(f));

        pnlTwkDetComparacion.Visibility = Visibility.Visible;
    }

    // Prompt 105, Tarea A: el aviso del pie, decidido por el ESTADO DE REVERSION del tweak.
    //
    // Solo se muestra con el tweak APLICADO: si esta en Off no hay nada que deshacer, y el aviso
    // seria ruido. En el estado 1 tampoco se muestra -- el bloque "Original / Resultante" del
    // cuerpo ya dice a que se vuelve, y repetirlo aca solo restaria peso a los otros dos casos,
    // que son los que el usuario necesita entender.
    private void RenderTweakDetailVueltaAtras(TweakDefinition def, bool aplicado)
    {
        var estado = TweakRegistry.EstadoReversion(def);

        if (!aplicado || estado == TweakRegistry.ReversionEstado.ConOriginal)
        {
            brdTwkDetVuelta.Visibility = Visibility.Collapsed;
            btnTwkDetReset.Visibility  = Visibility.Collapsed;
            return;
        }

        if (estado == TweakRegistry.ReversionEstado.SinOriginalConDefault)
        {
            lblTwkDetVuelta.Text      = TextoVueltaConDefault;
            btnTwkDetReset.Visibility = Visibility.Visible;
        }
        else
        {
            // Estado 3: texto y NADA de boton. El unico aporte posible es decirle que tocar a mano,
            // y eso ya esta en "Que cambia" -- se lo señala solo si esa seccion existe de verdad.
            lblTwkDetVuelta.Text = pnlTwkDetQueCambia.Visibility == Visibility.Visible
                ? TextoVueltaSinNada + TextoVueltaVerObjetivo
                : TextoVueltaSinNada;
            btnTwkDetReset.Visibility = Visibility.Collapsed;
        }

        brdTwkDetVuelta.Visibility = Visibility.Visible;
    }

    private void CloseTweakDetail()
    {
        tweakDetailOverlay.Visibility = Visibility.Collapsed;
        _tweakDetailDef = null;
        // Soltar los enlaces a la card: dejarlos vivos mantendria la ficha reaccionando a cambios
        // de un tweak que ya no se esta mirando.
        System.Windows.Data.BindingOperations.ClearBinding(lblTwkDetEstado, TextBlock.TextProperty);
        System.Windows.Data.BindingOperations.ClearBinding(lblTwkDetEstado, TextBlock.ForegroundProperty);
        // Se vacian las dos listas generadas: si el usuario abre otra ficha, OpenTweakDetail las
        // limpia igual, pero dejar los controles vivos mientras la ficha esta cerrada no aporta
        // nada y mantiene referencias a brushes/paneles de un tweak que ya no se esta mirando.
        pnlTwkDetObjetivo.Children.Clear();
        pnlTwkDetComparacionFilas.Children.Clear();
    }

    // Barra de estado + pie. Se separa de OpenTweakDetail porque tambien corre cuando el estado
    // cambia con la ficha ABIERTA (el usuario toca el toggle de la ficha o el de la card de
    // atras): UpdateTweakCardUi la llama al final si la ficha esta mostrando ese mismo tweak.
    private void RenderTweakDetailEstado()
    {
        if (_tweakDetailDef is not { } def) return;

        var  estado = _lastKnownTweakState.TryGetValue(def.Id, out var st) ? st : TweakState.Off;
        bool on     = estado == TweakState.On;
        bool na     = estado == TweakState.NoAplicable;

        // El TEXTO y su color los pone el Binding a la card (ver OpenTweakDetail). Aca solo el
        // tratamiento visual del contenedor, que si depende del estado y no del mensaje: verde
        // aplicado, gris neutro sin aplicar, azul (info) no disponible -- los mismos colores que ya
        // usa el texto de estado de las cards.
        string tinte = na ? "00C8FF" : on ? "22C55E" : "888888";
        dotTwkDetEstado.Fill        = na ? BrushBlue : on ? BrushGreen : BrushLicFree;
        brdTwkDetEstado.Background  = BrushFromHex("#14" + tinte);
        brdTwkDetEstado.BorderBrush = BrushFromHex("#40" + tinte);

        // Prompt 105: tiempo RELATIVO, con la fecha exacta a un hover. En el corte 104 esto tenia
        // que ser absoluto porque la fecha era la de la primera aplicacion de la historia y
        // sobrevivia a los reverts; ahora SetAppliedAt la refresca en cada aplicacion exitosa y la
        // limpia al revertir, asi que "hace 3 dias" se refiere de verdad a la aplicacion vigente.
        var fecha = App.TweakState.ReadAppliedAt(def.Id);
        if (on && fecha is DateTime d)
        {
            lblTwkDetFecha.Text    = $"Aplicado {TiempoRelativo(d)}";
            lblTwkDetFecha.ToolTip = $"Aplicado el {d:dd/MM/yyyy} a las {d:HH:mm:ss}";
        }
        else
        {
            lblTwkDetFecha.Text    = "";
            lblTwkDetFecha.ToolTip = null;
        }

        // Mismo guard _tweaksSyncing que usa UpdateTweakCardUi con el toggle de la card: escribir
        // IsChecked dispara Checked/Unchecked sincronicamente, y sin el guard sincronizar la ficha
        // aplicaria o revertiria el tweak de verdad.
        _tweaksSyncing = true;
        try { tglTwkDet.IsChecked = on; }
        finally { _tweaksSyncing = false; }

        // El toggle de la ficha espeja la habilitacion del de la card: si el barrido no pudo leer
        // el estado, MarkTweakCardUnreadable deshabilito ese toggle por un motivo que vale igual
        // aca (aplicar un tweak que ya estaba On corrompe el respaldo del original).
        bool cardHabilitada = _tweakCardRefs.TryGetValue(def.Id, out var refs) && refs.Switch.IsEnabled;
        tglTwkDet.IsEnabled  = !na && cardHabilitada;
        lblTwkDetToggle.Text = na ? "No disponible" : on ? "Aplicado" : "No aplicado";

        RenderTweakDetailComparacion(def);
        RenderTweakDetailVueltaAtras(def, on);
    }

    // Fila de "que toca": la ruta/nombre arriba y el valor objetivo abajo. Las rutas de registro
    // van en Consolas porque son literales que el usuario puede querer pegar en regedit; los
    // nombres de servicio no, son texto comun.
    private Border BuildTweakDetailObjetivoRow(string que, string valor, bool mono)
    {
        var fuente = new System.Windows.Media.FontFamily(mono ? "Consolas" : "Segoe UI");
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = que, FontSize = 10.5, FontFamily = fuente,
            Foreground = (Brush)FindResource("BrushFg2"), TextWrapping = TextWrapping.Wrap,
        });
        sp.Children.Add(new TextBlock
        {
            Text = valor, FontSize = 10.5, FontFamily = fuente, Foreground = BrushBlue,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0),
        });
        return new Border
        {
            Background   = (Brush)FindResource("BrushCtrl"),
            CornerRadius = new CornerRadius(4),
            Padding      = new Thickness(9, 6, 9, 6),
            Margin       = new Thickness(0, 0, 0, 5),
            Child        = sp,
        };
    }

    // Fila del bloque Original / Resultante: etiqueta arriba, y abajo los dos valores separados por
    // una flecha. Las dos columnas son Star para que un valor largo de un lado no aplaste al otro.
    private Border BuildTweakDetailComparacionRow(TweakRegistry.ComparacionFila f)
    {
        var valores = new Grid();
        valores.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        valores.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        valores.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var original = new TextBlock
        {
            Text = f.Original, FontSize = 11, Foreground = (Brush)FindResource("BrushFgMuted"),
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        };
        var flecha = new TextBlock
        {
            Text = "→", FontSize = 11, Foreground = BrushGray,
            Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        var resultante = new TextBlock
        {
            Text = f.Resultante, FontSize = 11, Foreground = BrushBlue,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(original, 0);
        Grid.SetColumn(flecha, 1);
        Grid.SetColumn(resultante, 2);
        valores.Children.Add(original);
        valores.Children.Add(flecha);
        valores.Children.Add(resultante);

        var sp = new StackPanel();
        sp.Children.Add(new TextBlock
        {
            Text = f.Etiqueta, FontSize = 10, FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("BrushFg2"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4),
        });
        sp.Children.Add(valores);

        return new Border
        {
            Background   = (Brush)FindResource("BrushCtrl"),
            CornerRadius = new CornerRadius(4),
            Padding      = new Thickness(9, 6, 9, 6),
            Margin       = new Thickness(0, 0, 0, 5),
            Child        = sp,
        };
    }

    // ══ Prompt 106: acciones en masa del tab Tweaks ════════════════════════════════════════
    // Tres acciones sobre los 24 tweaks del tab (los 3 de Red viven en Network y ninguna las
    // toca). Las tres comparten el mismo esqueleto: armar la seleccion -> confirmar mostrando QUE
    // va a pasar -> ejecutar en secuencia -> informar el resultado real.
    //
    // NINGUNA aplica nada por su cuenta: cada tweak individual pasa por ApplyTweakAsync /
    // RevertTweakAsync / ResetTweakToDefaultAsync, exactamente los mismos metodos que usa el
    // toggle de la card. No hay un camino de aplicacion paralelo. Eso importa por tres motivos que
    // se perderian con un atajo: (1) el guard "if (!HasEntry(id))" que protege el valor original
    // vive dentro de cada AplicarAsync y solo se respeta si se pasa por ahi; (2) el refresco de la
    // fecha (prompt 105) esta en ApplyTweakAsync; y (3) el refresco de la UI -- card, contadores
    // de cabecera, barras por categoria, ficha y contador del Home -- cuelga de UpdateTweakCardUi,
    // que esos metodos ya llaman con el estado REAL releido, no con el que se esperaba.

    private enum ModoMasivo { Aplicar, Revertir, RestablecerDefault }

    private List<TweakDefinition> TweaksDelTab() =>
        [.. App.Tweaks.All.Where(t => t.Categoria != TweakCategoria.Red)];

    private TweakState EstadoConocido(TweakDefinition t) =>
        _lastKnownTweakState.TryGetValue(t.Id, out var st) ? st : TweakState.Off;

    // Candidatos de cada accion. NoAplicable queda afuera de las dos de aplicar: su toggle esta
    // deshabilitado por algo (ej. SysMain/WSearch sin SSD) y meterlo en el lote seria prometer
    // algo que el propio tweak ya dijo que no puede hacer.
    private List<TweakDefinition> PendientesRecomendados() =>
        [.. TweaksDelTab().Where(t => t.Recomendado && EstadoConocido(t) == TweakState.Off)];

    private List<TweakDefinition> PendientesTodos() =>
        [.. TweaksDelTab().Where(t => EstadoConocido(t) == TweakState.Off)];

    private List<TweakDefinition> AplicadosDelTab() =>
        [.. TweaksDelTab().Where(t => EstadoConocido(t) == TweakState.On)];

    // Habilitacion + motivo. Se llama desde UpdateTweaksHeaderCounters, que ya corre despues del
    // barrido inicial y despues de CADA cambio de estado, asi que los botones siguen la realidad
    // sin ningun disparador propio. El prompt pide que un boton sin nada que hacer se DESHABILITE
    // con el motivo a la vista, en vez de abrir un dialogo vacio.
    private void UpdateTweaksBulkButtons()
    {
        bool ocupado = App.Worker.IsRunning;

        int recom = PendientesRecomendados().Count;
        int todos = PendientesTodos().Count;
        int on    = AplicadosDelTab().Count;

        btnTwkApplyRecom.IsEnabled = !ocupado && recom > 0;
        btnTwkApplyRecom.ToolTip   = ocupado ? "Hay una operacion en curso."
            : recom > 0 ? $"Aplica {recom} de los 11 tweaks recomendados que todavia no estan aplicados."
            : "Todos los tweaks recomendados ya estan aplicados.";

        btnTwkApplyAll.IsEnabled = !ocupado && todos > 0;
        btnTwkApplyAll.ToolTip   = ocupado ? "Hay una operacion en curso."
            : todos > 0 ? $"Aplica los {todos} tweaks de este tab que todavia no estan aplicados."
            : "Todos los tweaks de este tab ya estan aplicados.";

        btnTwkResetAll.IsEnabled = !ocupado && on > 0;
        btnTwkResetAll.ToolTip   = ocupado ? "Hay una operacion en curso."
            : on > 0 ? $"Deshace los {on} tweaks aplicados de este tab, cada uno por la via que tenga disponible."
            : "No hay tweaks aplicados para restablecer.";
    }

    // ── Aplicar recomendados / Aplicar todos ───────────────────────────────────────────────
    private async Task RunTweaksBulkApplyAsync(bool soloRecomendados)
    {
        var seleccion = soloRecomendados ? PendientesRecomendados() : PendientesTodos();
        if (seleccion.Count == 0) { UpdateTweaksBulkButtons(); return; }

        int reinicios = seleccion.Count(t => t.RequiereReinicio);

        // Impacto alto = requiere reinicio, o es uno de los que no tienen vuelta atras automatica.
        // Lo segundo se evalua por RestablecerDefaultAsync == null y no por EstadoReversion: son
        // los 7 tweaks que, si el respaldo del valor original llegara a fallar, no tienen NINGUN
        // valor de fabrica al que recurrir. Es una propiedad estable del tweak, no un estado del
        // momento -- y sobre un candidato a aplicar (que hoy esta en Off) el estado del momento
        // diria "sin vuelta atras" de algo que va a capturar su original en cuanto se aplique.
        var plan = seleccion.Select(t => new PlanAction(
            t.Categoria,
            t.Nombre,
            t.Descripcion
              + (t.RequiereReinicio ? " · Requiere reiniciar el equipo." : "")
              + (t.RestablecerDefaultAsync is null
                    ? " · Sin valor de fabrica de Windows: si el respaldo del valor original fallara, no habria a que volver."
                    : ""),
            t.RequiereReinicio || t.RestablecerDefaultAsync is null ? "high" : "low")).ToList();

        string queCosa = soloRecomendados ? "recomendados" : "de este tab";
        string resumen = $"Se van a aplicar {plan.Count} tweaks {queCosa}."
                       + (reinicios > 0
                            ? $" {reinicios} {(reinicios == 1 ? "necesita" : "necesitan")} reiniciar el equipo para tener efecto completo."
                            : "");

        var dialog = new ConfirmOptimizationDialog(
            plan,
            titulo:         soloRecomendados ? "Aplicar tweaks recomendados" : "Aplicar todos los tweaks",
            textoConfirmar: soloRecomendados ? "Aplicar recomendados" : "Aplicar todos",
            resumen:        resumen,
            nota:           "Cada tweak se puede revertir de a uno desde su card.")
        { Owner = this };
        if (dialog.ShowDialog() != true) return;

        await EjecutarMasivoAsync(
            [.. seleccion.Select(t => (t, ModoMasivo.Aplicar))],
            soloRecomendados ? "Aplicando tweaks recomendados" : "Aplicando todos los tweaks");
    }

    // ── Restablecer todo ───────────────────────────────────────────────────────────────────
    // El listado distingue las TRES situaciones del corte 105, porque prometen cosas distintas:
    // volver al valor propio del usuario no es lo mismo que escribir el de fabrica, y no avisarlo
    // seria justo el tipo de promesa vaga que este dialogo existe para evitar.
    private async Task RunTweaksBulkResetAsync()
    {
        var aplicados = AplicadosDelTab();
        if (aplicados.Count == 0) { UpdateTweaksBulkButtons(); return; }

        var conOriginal = new List<TweakDefinition>();
        var conDefault  = new List<TweakDefinition>();
        var sinNada     = new List<TweakDefinition>();
        foreach (var t in aplicados)
            switch (TweakRegistry.EstadoReversion(t))
            {
                case TweakRegistry.ReversionEstado.ConOriginal:           conOriginal.Add(t); break;
                case TweakRegistry.ReversionEstado.SinOriginalConDefault: conDefault.Add(t);  break;
                default:                                                  sinNada.Add(t);     break;
            }

        var accionables = conOriginal.Concat(conDefault).ToList();
        if (accionables.Count == 0)
        {
            // Todo lo aplicado esta en estado 3: no hay nada que ejecutar. Se dice, no se abre un
            // dialogo con una lista vacia.
            System.Windows.MessageBox.Show(
                "Los tweaks aplicados de este tab no tienen ninguna vuelta atras automatica: no hay "
                + "un valor original guardado ni un valor de fabrica de Windows confiable para ellos.\n\n"
                + string.Join("\n", sinNada.Select(t => "  · " + t.Nombre)),
                "WinBoost - Sin vuelta atras automatica",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int reinicios = accionables.Count(t => t.RequiereReinicio);

        var plan = new List<PlanAction>();
        plan.AddRange(conOriginal.Select(t => new PlanAction(
            t.Categoria, t.Nombre,
            "Revertir · Vuelve al valor que tenias antes de que WinBoost lo aplicara."
              + (t.RequiereReinicio ? " Requiere reiniciar el equipo." : ""),
            t.RequiereReinicio ? "high" : "low")));
        plan.AddRange(conDefault.Select(t => new PlanAction(
            t.Categoria, t.Nombre,
            "Valor de fabrica · No hay un valor original guardado, se escribe el default de Windows, "
              + "que puede no ser el que tenias."
              + (t.RequiereReinicio ? " Requiere reiniciar el equipo." : ""),
            t.RequiereReinicio ? "high" : "low")));

        string resumen = $"Se van a deshacer {accionables.Count} tweaks: "
                       + $"{conOriginal.Count} {(conOriginal.Count == 1 ? "vuelve" : "vuelven")} a tu valor original y "
                       + $"{conDefault.Count} {(conDefault.Count == 1 ? "se lleva" : "se llevan")} al valor de fabrica de Windows."
                       + (reinicios > 0
                            ? $" {reinicios} {(reinicios == 1 ? "necesita" : "necesitan")} reiniciar el equipo."
                            : "");

        var dialog = new ConfirmOptimizationDialog(
            plan,
            titulo:          "Restablecer todos los tweaks",
            textoConfirmar:  "Restablecer todo",
            resumen:         resumen,
            nota:            "El valor de fabrica de Windows puede no coincidir con el que tenias.",
            noTocados:       [.. sinNada.Select(t => t.Nombre)],
            tituloNoTocados: "Quedan como estan: sin vuelta atras automatica")
        { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var items = new List<(TweakDefinition, ModoMasivo)>();
        items.AddRange(conOriginal.Select(t => (t, ModoMasivo.Revertir)));
        items.AddRange(conDefault.Select(t => (t, ModoMasivo.RestablecerDefault)));

        await EjecutarMasivoAsync(items, "Restableciendo tweaks");
    }

    // ── Ejecutor comun ─────────────────────────────────────────────────────────────────────
    // SECUENCIAL, no en paralelo. El barrido de LECTURA del corte 102 si es paralelo y esta bien
    // que lo sea, pero escribir es otra cosa:
    //   - Varios tweaks salen a procesos externos que comparten estado global del sistema. Power y
    //     FastStartup los dos llaman "powercfg /hibernate"; Power hace "/setactive" mientras
    //     PoliticaTermica hace "/setacvalueindex SCHEME_CURRENT ... + /setactive SCHEME_CURRENT".
    //     En paralelo se pisan y el ultimo en terminar gana, sin ningun error visible.
    //   - HPET corre tres bcdedit cuyo orden importa.
    //   - Todos escriben el mismo tweak_state.json a traves de un unico lock: en paralelo se
    //     serializarian igual, con contencion en vez de velocidad.
    // El ahorro seria de segundos sobre una accion que el usuario dispara a mano una vez; la
    // correccion vale mas. Ante la duda, secuencial.
    //
    // Progreso: se reusa el mecanismo que la app ya tiene para operaciones largas -- App.Worker
    // (lock IsRunning + cancelacion) + el overlay de Consola con su barra y su log en vivo, igual
    // que TRIM/Desfrag y bloatware. No se invento nada: ademas de mostrar el avance, el overlay es
    // modal, asi que tapa el tab y evita que el usuario toque un toggle individual en el medio del
    // lote. La UI no se bloquea porque cada AplicarAsync hace su trabajo pesado en Task.Run.
    private async Task EjecutarMasivoAsync(List<(TweakDefinition Def, ModoMasivo Modo)> items, string titulo)
    {
        if (App.Worker.IsRunning)
        {
            ShowToast("Ya hay una operacion en curso (revisa la Consola).");
            return;
        }

        UpdateTweaksBulkButtons(); // los deshabilita: App.Worker.IsRunning todavia es false aca,
        int hechos = 0;            // asi que se vuelven a evaluar al final del RunAsync
        var fallos = new List<string>();

        OpenConsoleOverlay(running: true);
        bool completo = await App.Worker.RunAsync(async ct =>
        {
            // Se re-deshabilitan YA dentro del RunAsync, con IsRunning en true.
            UpdateTweaksBulkButtons();

            for (int i = 0; i < items.Count; i++)
            {
                // Cancelacion SOLO entre tweaks, nunca en el medio de uno: cortar a la mitad de un
                // Aplicar dejaria el tweak escrito a medias y sin su original capturado.
                ct.ThrowIfCancellationRequested();

                var (def, modo) = items[i];
                App.Progress.Set(i * 100 / items.Count, $"{def.Nombre} ({i + 1} de {items.Count})...");

                TweakOpResult r;
                if (modo == ModoMasivo.Aplicar)
                {
                    r = await ApplyTweakAsync(def);
                }
                else if (modo == ModoMasivo.Revertir)
                {
                    // El estado pudo cambiar entre el dialogo y este momento. Si ya no hay original
                    // se saltea con motivo, en vez de entrar a RevertTweakAsync y que su corte del
                    // no-op (prompt 105) abra un MessageBox en medio del lote.
                    r = TweakRegistry.EstadoReversion(def) == TweakRegistry.ReversionEstado.ConOriginal
                        ? await RevertTweakAsync(def)
                        : TweakOpResult.Fallo("dejo de tener un valor original guardado");
                }
                else
                {
                    r = await ResetTweakToDefaultAsync(def, confirmar: false);
                }

                if (r.Ok) hechos++;
                else      fallos.Add($"{def.Nombre}: {r.Error}");
            }
            App.Progress.Set(100, "Listo");
        }, startMsg: titulo, doneMsg: null);

        // Informe honesto: nunca "listo" a secas si algo fallo, y el conteo sale de lo que
        // realmente paso (cada operacion releyo el estado real del sistema), no de lo intentado.
        ConsoleOperationCompleted();

        string cierre = !completo && fallos.Count == 0 && hechos < items.Count
            ? $"{titulo}: cancelado. {hechos} de {items.Count} completados."
            : fallos.Count == 0
                ? $"{titulo}: {hechos} de {items.Count} completados."
                : $"{titulo}: {hechos} de {items.Count} completados, {fallos.Count} con problemas.";

        App.Logger.Log(cierre, fallos.Count == 0 && completo ? "ok" : "err");
        foreach (string f in fallos) App.Logger.Log($"  No se pudo: {f}", "err");

        if (fallos.Count > 0) SetConsoleChip("Completado con errores", BrushYellow);
        else if (!completo)   SetConsoleChip("Cancelado", BrushYellow);

        ShowToast(cierre);
        UpdateTweaksHeaderCounters(); // recalculo final sobre el estado real ya releido
    }

    // Fase C, Paso 1 (47_fase_c_paso1_seccion_network.txt): panel hermano de LoadTweaksTabAsync,
    // filtrado a Categoria=="Red" -- Nagle/TCP (mudados, misma AplicarAsync/RevertirAsync/
    // LeerEstadoAsync de siempre) + DisableIPv6 (nuevo). Mismo BuildTweakCard/UpdateTweakCardUi
    // que Tweaks, sin duplicar nada.
    private async Task LoadNetworkTabAsync()
    {
        pnlNetwork.Children.Clear();
        var tweaks = App.Tweaks.All.Where(t => t.Categoria == TweakCategoria.Red).ToList();
        foreach (var def in tweaks)
            pnlNetwork.Children.Add(BuildTweakCard(def));

        // DNSFlush (Fase C, Paso 2): quick action, no TweakDefinition -- se agrega al mismo panel
        // que las cards de toggle, despues de ellas.
        var dnsFlush = App.QuickActions.Find("DNSFlush");
        if (dnsFlush is not null) pnlNetwork.Children.Add(BuildQuickActionCard(dnsFlush));

        foreach (var def in tweaks)
            UpdateTweakCardUi(def.Id, await def.LeerEstadoAsync());

        await RefreshDnsCardAsync();
    }

    // Fase C, Paso 2 (48_fase_c_paso2_dns_dnsflush.txt): estado de la card de DNS, siempre leido en
    // vivo (nunca cacheado) -- mismo principio que UpdateTweakCardUi/LeerEstadoAsync.
    private async Task RefreshDnsCardAsync()
    {
        var status = await DnsPresetService.ReadStatusAsync();
        lblNetDnsStatus.Text = status.State switch
        {
            DnsState.Automatico     => "Estado actual: Automatico (DHCP).",
            DnsState.Proveedor      => $"Estado actual: {status.ProviderName}.",
            DnsState.Personalizado  => "Estado actual: Configuracion personalizada (no coincide con ningun proveedor conocido).",
            DnsState.SinAdaptadores => "No se detectaron adaptadores de red activos.",
            _                       => "",
        };
        lblNetDnsStatus.Foreground = (Brush)FindResource("BrushFgMuted");
        btnNetDnsRestore.IsEnabled = DnsPresetService.HasOriginalCaptured();
    }

    // Fase C, Paso 2 (48_fase_c_paso2_dns_dnsflush.txt): card reutilizable para
    // QuickActionDefinition -- mismo look que BuildTweakCard (Border/titulo/descripcion/status)
    // pero con un boton "Ejecutar" en vez del ToggleSwitch, ya que una accion rapida no tiene
    // On/Off. Pensada para reusarse tal cual cuando TRIM/Desfrag y el punto de restauracion migren
    // a este mismo patron.
    private Border BuildQuickActionCard(QuickActionDefinition def)
    {
        var status = new TextBlock { FontSize = 11, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("BrushFgMuted") };

        var button = new Button { Content = "Ejecutar", Style = (Style)FindResource("BtnSec"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0) };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try
            {
                status.Text       = await def.EjecutarAsync();
                status.Foreground = BrushGreen;
            }
            catch (Exception ex)
            {
                status.Text       = $"Error: {ex.Message}";
                status.Foreground = BrushRed;
            }
            finally { button.IsEnabled = true; }
        };

        var title = new TextBlock
        {
            Text       = def.Nombre.ToUpperInvariant(),
            FontSize   = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("BrushAccent"),
            Margin     = new Thickness(0, 0, 0, 12),
        };

        var left = new StackPanel();
        left.Children.Add(new TextBlock
        {
            Text         = def.Descripcion,
            FontSize     = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground   = (Brush)FindResource("BrushFg2"),
        });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(button, 1);
        grid.Children.Add(left);
        grid.Children.Add(button);

        var body = new StackPanel();
        body.Children.Add(title);
        body.Children.Add(grid);
        body.Children.Add(status);

        return new Border
        {
            Background      = (Brush)FindResource("BrushCard"),
            BorderBrush     = (Brush)FindResource("BrushAccent"),
            BorderThickness = new Thickness(0, 0, 0, 2),
            CornerRadius    = new CornerRadius(8),
            Padding         = new Thickness(18, 14, 18, 16),
            Margin          = new Thickness(0, 0, 0, 14),
            Child           = body,
        };
    }

    // Fase C, Paso 3 (49_fase_c_paso3_seccion_limpieza.txt): unico dato que necesita esta seccion
    // al abrir el tab -- si hay SSD, para Prefetch. Mismo SystemInfoService.HasSsd() liviano de la
    // Tanda 4 (no el SystemSnapshot completo del tab Optimizar clasico, que dispara 5 consultas WMI
    // de mas por un solo booleano).
    private async Task LoadLimpiezaTabAsync()
    {
        bool hasSsd = await Task.Run(SystemInfoService.HasSsd);
        if (!hasSsd)
        {
            // Mismo tratamiento visual que NoAplicable en la Tanda 4 (SvcSysMain/SvcWSearch):
            // control deshabilitado + motivo en el mismo color "info" (BrushBlue). Un CheckBox no
            // tiene una linea de status propia como las cards de toggle -- el motivo va directo en
            // el label en vez de un TextBlock aparte.
            chkCleanPrefetch.IsChecked  = false;
            chkCleanPrefetch.IsEnabled  = false;
            chkCleanPrefetch.Content    = "Prefetch (requiere SSD)";
            chkCleanPrefetch.Foreground = BrushBlue;
        }
    }

    // Fase C, Paso 3: dialogo de confirmacion (ConfirmOptimizationDialog, el mismo del tab
    // Optimizar clasico -- agrupa por categoria y ya muestra el banner de impacto alto; con 8 items
    // "Limpieza" arma un solo grupo y preserva la advertencia de EventLogs sin cambiar nada del
    // dialogo) + OptimizationService.CleanupTweaks (subida a internal, Paso 4) sobre una instancia
    // NUEVA -- new OptimizationService(), no App.Optimizer -- mismo criterio que
    // TweakRegistry.ApplyPageFileAsync (Fase B): evita compartir _applied/_skipped/Log con la
    // instancia singleton que usa el tab Optimizar clasico.
    private async Task RunLimpiezaAsync()
    {
        var items = new (string Id, CheckBox Chk, string Label, string Detail, string Impact)[]
        {
            ("TempUser",  chkCleanTempUser,  "Temp usuario",         "%TEMP% - archivos temporales del perfil de usuario",         "low"),
            ("TempSys",   chkCleanTempSys,   "Temp sistema",         @"C:\Windows\Temp - temporales del sistema operativo",        "low"),
            ("Prefetch",  chkCleanPrefetch,  "Prefetch (SSD)",       @"C:\Windows\Prefetch - solo recomendado en SSD",             "low"),
            ("WinUpdate", chkCleanWinUpdate, "Cache Windows Update", @"SoftwareDistribution\Download - paquetes ya instalados",    "low"),
            ("Browsers",  chkCleanBrowsers,  "Cache navegadores",    "Chrome, Edge, Firefox, Brave, Opera - no borra contrasenas", "low"),
            ("Recycle",   chkCleanRecycle,   "Papelera",             "Vacia la papelera permanentemente",                          "low"),
            ("EventLogs", chkCleanEventLogs, "Logs de eventos",
                "Borra logs Aplicacion/Sistema/etc. Log de Seguridad NO se toca. Elimina registros forenses.", "high"),
            // Prompt 75: "Cache profunda" (ex-card de Herramientas). Subsume al viejo checkbox
            // "Thumbnails" -- el paso 1 de DeepClean cubre la misma carpeta (%LocalAppData%\
            // Microsoft\Windows\Explorer) mejor, con el Explorador detenido. Impacto "high" por el
            // reinicio forzado del Explorador. La clave "Thumb" de CleanupTweaks se conserva para
            // el -Silent de CLI (los presets la usan); solo se saco el checkbox de la UI.
            ("DeepClean", chkCleanDeep,      "Cache profunda",
                "Reinicia el Explorador (parpadeo 2-3 s, cierra ventanas). Limpia cache de iconos/miniaturas, WER, logs CBS/DISM y shaders D3D.", "high"),
        };

        var sel  = items.ToDictionary(i => i.Id, i => i.Chk.IsChecked == true);
        var plan = items.Where(i => i.Chk.IsChecked == true)
                         .Select(i => new PlanAction("Limpieza", i.Label, i.Detail, i.Impact))
                         .ToList();

        if (plan.Count == 0)
        {
            lblLimpiezaResult.Text       = "No hay items seleccionados.";
            lblLimpiezaResult.Foreground = (Brush)FindResource("BrushFgMuted");
            return;
        }

        var dialog = new ConfirmOptimizationDialog(plan) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        btnRunLimpieza.IsEnabled    = false;
        lblLimpiezaResult.Text       = "Limpiando...";
        lblLimpiezaResult.Foreground = (Brush)FindResource("BrushFgMuted");
        try
        {
            bool   hasSsd   = await Task.Run(SystemInfoService.HasSsd);
            string sysDrive = (Environment.GetEnvironmentVariable("SystemDrive") ?? "C:") + @"\";
            double freedMb  = await Task.Run(() => new OptimizationService().CleanupTweaks(sel, hasSsd, sysDrive));

            lblLimpiezaResult.Text       = $"Limpieza completada: {freedMb:F1} MB liberados. Detalle por item en la Consola.";
            lblLimpiezaResult.Foreground = BrushGreen;
        }
        catch (Exception ex)
        {
            lblLimpiezaResult.Text       = $"Error: {ex.Message}";
            lblLimpiezaResult.Foreground = BrushRed;
        }
        finally { btnRunLimpieza.IsEnabled = true; }
    }

    // Fase C, Paso 4 (50_fase_c_paso4_5_trim_herramientas_restore_home.txt): mismo mecanismo que
    // OnRunOptimizationAsync/Desinstalar bloatware para una operacion larga y cancelable --
    // App.Worker.RunAsync (lock IsRunning + CancellationTokenSource) + OpenConsoleOverlay (progreso
    // y log en vivo + "Detener", ya cableado a App.Worker.Cancel()). No se inventa un mecanismo de
    // progreso/cancelacion propio: TrimTweaksAsync ya tiene el suyo (CancellationToken + loop de
    // progreso cada 1s) -- forzarlo en un patron mas simple (tipo QuickActionDefinition) lo habria
    // perdido.
    private async Task RunTrimAsync()
    {
        if (App.Worker.IsRunning)
        {
            lblTrimStatus.Text       = "Ya hay una operacion en curso (revisa la Consola).";
            lblTrimStatus.Foreground = BrushRed;
            return;
        }

        btnRunTrim.IsEnabled     = false;
        lblTrimStatus.Text       = "Iniciando...";
        lblTrimStatus.Foreground = (Brush)FindResource("BrushFgMuted");

        bool hasSsd = (_systemInfo ?? await App.SystemInfo.GetSystemInfoAsync()).HasSsd;

        OpenConsoleOverlay(running: true);
        bool ok = await App.Worker.RunAsync(
            ct => new OptimizationService().TrimTweaksAsync(hasSsd, ct),
            startMsg: "Iniciando TRIM/Desfrag...",
            doneMsg:  "TRIM/Desfrag completado");
        ConsoleOperationCompleted();

        btnRunTrim.IsEnabled     = true;
        lblTrimStatus.Text       = ok
            ? "TRIM/Desfrag completado. Detalle en la Consola."
            : "Cancelado o con errores -- revisa la Consola para el detalle.";
        lblTrimStatus.Foreground = ok ? BrushGreen : BrushYellow;
    }

    private Border BuildTweakCard(TweakDefinition def)
    {
        var toggle = new Wpf.Ui.Controls.ToggleSwitch
        {
            Margin            = new Thickness(16, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            OnContent         = "Activo",
            OffContent        = "Inactivo",
        };
        var status = new TextBlock { FontSize = 11, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };

        // Panel "Restablecer a default de Windows" (prompt 71): solo para los 20 tweaks "Seguro"
        // (def.RestablecerDefaultAsync != null). Arranca oculto; UpdateTweakCardUi lo muestra
        // cuando el tweak esta On y no hay Original capturado (el escenario que bloquea "Revertir").
        StackPanel? resetPanel = null;
        if (def.RestablecerDefaultAsync is not null)
        {
            var resetHint = new TextBlock
            {
                Text         = "WinBoost no guardo un valor original para este tweak, asi que \"Revertir\" no " +
                               "puede volver a lo que tenias. Podes dejarlo en el valor de fabrica de Windows " +
                               "(no necesariamente lo que tenias antes en este equipo):",
                FontSize     = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground   = BrushYellow,
            };
            var resetBtn = new Button
            {
                Content             = "Restablecer a default de Windows",
                Style               = (Style)FindResource("BtnSec"),
                FontSize            = 11,
                Margin              = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            };
            resetBtn.Click += async (_, _) => await ResetTweakToDefaultAsync(def);
            resetPanel = new StackPanel { Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
            resetPanel.Children.Add(resetHint);
            resetPanel.Children.Add(resetBtn);
        }

        _tweakCardRefs[def.Id] = (toggle, status, resetPanel);

        toggle.Checked   += async (_, _) => { if (!_tweaksSyncing) await ApplyTweakAsync(def); };
        toggle.Unchecked += async (_, _) => { if (!_tweaksSyncing) await RevertTweakAsync(def); };

        var title = new TextBlock
        {
            Text       = def.Nombre.ToUpperInvariant(),
            FontSize   = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("BrushAccent"),
            Margin     = new Thickness(0, 0, 0, 12),
        };

        var left = new StackPanel();
        left.Children.Add(new TextBlock
        {
            Text          = def.Descripcion,
            FontSize      = 12,
            TextWrapping  = TextWrapping.Wrap,
            Foreground    = (Brush)FindResource("BrushFg2"),
        });
        if (def.RequiereReinicio)
            left.Children.Add(new TextBlock
            {
                Text         = "Requiere reiniciar el equipo para tener efecto completo.",
                FontSize     = 10,
                FontWeight   = FontWeights.SemiBold,
                Foreground   = BrushYellow,
                TextWrapping = TextWrapping.Wrap,
                Margin       = new Thickness(0, 4, 0, 0),
            });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(left, 0);
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(left);
        grid.Children.Add(toggle);

        var body = new StackPanel();
        body.Children.Add(title);
        body.Children.Add(grid);
        body.Children.Add(status);
        if (resetPanel is not null) body.Children.Add(resetPanel);

        return new Border
        {
            Background      = (Brush)FindResource("BrushCard"),
            BorderBrush     = (Brush)FindResource("BrushAccent"),
            BorderThickness = new Thickness(0, 0, 0, 2),
            CornerRadius    = new CornerRadius(8),
            Padding         = new Thickness(18, 14, 18, 16),
            Margin          = new Thickness(0, 0, 0, 14),
            Child           = body,
        };
    }

    // Fuente de verdad SIEMPRE es LeerEstadoAsync contra el sistema real, nunca el store -- por
    // eso esto se llama tanto en la carga inicial como despues de cada Aplicar/Revertir (incluso
    // si tiro excepcion), para que el switch nunca muestre algo que no se pudo confirmar de verdad.
    private void UpdateTweakCardUi(string id, TweakStatus status)
    {
        // Bookkeeping para la card "Tweaks activos" del Home (prompt 62): todo render de una card
        // pasa por aca (carga inicial de Tweaks/Network, y cada Aplicar/Revertir), asi que este es
        // el unico lugar que necesita escribir el ultimo estado conocido -- gratis, sin barrido
        // extra. Se guarda incluso si la card todavia no existe (id valido pero _tweakCardRefs sin
        // entrada) para que el primer Aplicar/Revertir de una card recien creada ya tenga una base
        // real, no default(TweakState).
        _lastKnownTweakState[id] = status.State;

        if (!_tweakCardRefs.TryGetValue(id, out var refs)) return;

        _tweaksSyncing = true;
        try { refs.Switch.IsChecked = status.State == TweakState.On; }
        finally { _tweaksSyncing = false; }

        refs.Switch.IsEnabled = status.State != TweakState.NoAplicable;
        // status.Motivo en On (prompt 51, tweak "Power"): la mayoria de los tweaks no lo setea
        // (queda null, TweakStatus.On es el static field compartido) y cae en el "Aplicado."
        // generico de siempre -- Power es el primer caso que necesita decir la verdad de que se
        // aplico realmente segun el tipo de maquina (Ultimate Performance vs. Alto Rendimiento),
        // en vez de un texto identico en desktop y laptop.
        refs.Status.Text = status.State switch
        {
            TweakState.On          => status.Motivo ?? "Aplicado.",
            TweakState.Off         => "No aplicado.",
            TweakState.NoAplicable => $"No disponible: {status.Motivo}",
            _                      => "",
        };
        // NoAplicable (primer caso real: SvcSysMain/SvcWSearch sin SSD, Fase B Tanda 4) usaba el
        // mismo BrushLicFree que Off -- el toggle deshabilitado (arriba) ya lo distingue de un
        // vistazo, pero el texto de estado se veia identico a "No aplicado.", como si el usuario
        // pudiera simplemente prenderlo. BrushBlue = #00C8FF, el color "info" de la guia de estilo
        // (CLAUDE.md: ok/warn/err/info), reusado tal cual -- no se creo un brush nuevo.
        refs.Status.Foreground = status.State switch
        {
            TweakState.On          => BrushGreen,
            TweakState.NoAplicable => BrushBlue,
            _                      => BrushLicFree,
        };

        // "Restablecer a default de Windows" (prompt 71): visible SOLO si (1) el tweak lo soporta
        // -- refs.ResetPanel != null encapsula "es uno de los 20 Seguro", se setea en
        // BuildTweakCard --, (2) esta On, y (3) TweakStateStore no tiene un Original capturado
        // (mismo HasEntry que hoy determina si "Revertir" es no-op). Con Original real, "Revertir"
        // ya resuelve el caso: no se muestra este boton para no duplicar acciones.
        if (refs.ResetPanel is not null)
            refs.ResetPanel.Visibility =
                status.State == TweakState.On && !App.TweakState.HasEntry(id)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

        // Prompt 102: los contadores y barras de la cabecera y de los encabezados de seccion se
        // recalculan aca porque este es el unico embudo por el que pasa TODO render de card (carga
        // inicial y cada Aplicar/Revertir). Guardado por _tweaksLoaded: si el tab nunca se abrio,
        // _lastKnownTweakState esta incompleto y contar daria un numero falso.
        if (_tweaksLoaded && !_tweaksSweeping) UpdateTweaksHeaderCounters();

        // Prompt 104: si la ficha esta abierta MOSTRANDO ESTE tweak, su barra de estado, su fecha,
        // su toggle y su boton de restablecer se recalculan por el mismo embudo. Asi da igual si el
        // cambio vino del toggle de la ficha o del de la card de atras: los dos quedan iguales.
        if (_tweakDetailDef?.Id == id) RenderTweakDetailEstado();
    }

    // Prompt 106: los tres metodos de accion individual pasan a DEVOLVER su resultado. Antes lo
    // escribian solo en el TextBlock de estado de la card, que alcanza cuando el usuario esta
    // mirando ESA card -- pero las acciones en masa necesitan saber cuales fallaron para poder
    // informarlo al final. Nada mas cambia: el cuerpo es el mismo y los llamadores viejos (los
    // toggles) simplemente ignoran el valor.
    private readonly record struct TweakOpResult(bool Ok, string? Error)
    {
        internal static readonly TweakOpResult Exito = new(true, null);
        internal static TweakOpResult Fallo(string motivo) => new(false, motivo);
    }

    private async Task<TweakOpResult> ApplyTweakAsync(TweakDefinition def)
    {
        if (!_tweakCardRefs.TryGetValue(def.Id, out var refs))
            return TweakOpResult.Fallo("la card del tweak no esta construida");
        try
        {
            await def.AplicarAsync();
            var status = await def.LeerEstadoAsync();

            // Prompt 105: la fecha pasa a ser la de la ULTIMA aplicacion, no la de la primera de la
            // historia. Se refresca aca y no dentro de cada AplicarAsync por dos motivos: es el
            // unico embudo por el que pasan las aplicaciones desde la UI (Tweaks y Network), y
            // sobre todo porque los AplicarAsync solo tocan el store bajo "if (!HasEntry(id))" --
            // ese guard protege el valor Original y NO se toca. SetAppliedAt ni mira ese campo.
            //
            // Solo si el tweak quedo realmente aplicado: fechar una aplicacion que no prendio
            // seria mentir. En la PRIMERA aplicacion SaveOriginal ya escribio una fecha unos
            // milisegundos antes; reescribirla es un no-op real (SetAppliedAt corta si el valor no
            // cambia) y deja una sola regla en vez de dos: toda aplicacion exitosa refresca.
            if (status.State == TweakState.On) App.TweakState.SetAppliedAt(def.Id, DateTime.Now);

            AdjustActiveTweaksCache(def.Id, status.State); // antes de UpdateTweakCardUi: necesita el ultimo estado conocido
            UpdateTweakCardUi(def.Id, status);
            // Mismo Motivo honesto que UpdateTweakCardUi (prompt 51) -- sin el, este texto pisaba
            // el de arriba con un "Aplicado." generico apenas 2 lineas despues de haberlo seteado
            // bien.
            string baseText = status.Motivo ?? "Aplicado.";
            refs.Status.Text = def.RequiereReinicio
                ? $"{baseText} Reinicia el equipo para que tenga efecto completo."
                : baseText;
            refs.Status.Foreground = def.RequiereReinicio ? BrushYellow : BrushGreen;
            App.Logger.Log($"{def.Nombre}: aplicado", "ok");

            // "Sin excepcion" no es lo mismo que "aplicado": una clave protegida por ACL o un
            // NoAplicable sobrevenido dejan el tweak sin prender y eso es un fallo que la accion
            // en masa tiene que contar como tal.
            return status.State == TweakState.On
                ? TweakOpResult.Exito
                : TweakOpResult.Fallo(status.State == TweakState.NoAplicable
                    ? $"no disponible en este equipo ({status.Motivo})"
                    : "quedo sin aplicar");
        }
        catch (Exception ex)
        {
            var real = await def.LeerEstadoAsync(); // revierte el switch al estado real
            AdjustActiveTweaksCache(def.Id, real.State);
            UpdateTweakCardUi(def.Id, real);
            refs.Status.Text       = $"Error al aplicar: {ex.Message}";
            refs.Status.Foreground = BrushRed;
            return TweakOpResult.Fallo(ex.Message);
        }
    }

    private async Task<TweakOpResult> RevertTweakAsync(TweakDefinition def)
    {
        if (!_tweakCardRefs.TryGetValue(def.Id, out var refs))
            return TweakOpResult.Fallo("la card del tweak no esta construida");

        // Prompt 105, Tarea B: el no-op silencioso se corta ACA, antes de ejecutar nada. Hasta
        // ahora se llamaba a RevertirAsync, que devolvia sin hacer nada por su guard HasEntry, y
        // recien despues la UI se enteraba releyendo el estado y avisaba en ambar -- el usuario
        // veia el switch volver solo a On sin entender por que.
        //
        // Este es el UNICO camino de reversion de toda la app: tanto el toggle de la card
        // (BuildCompactTweakCard / BuildTweakCard) como el de la ficha (tglTwkDet) llaman aca. Al
        // poner el corte en este metodo los dos caminos quedan unificados sin duplicar nada.
        if (TweakRegistry.EstadoReversion(def) != TweakRegistry.ReversionEstado.ConOriginal)
        {
            await ExplicarReversionImposibleAsync(def, refs);
            return TweakOpResult.Fallo("no hay un valor original guardado");
        }

        try
        {
            await def.RevertirAsync();
            var status = await def.LeerEstadoAsync();
            AdjustActiveTweaksCache(def.Id, status.State); // antes de UpdateTweakCardUi: necesita el ultimo estado conocido
            UpdateTweakCardUi(def.Id, status);

            // RevertirAsync es no-op si WinBoost nunca aplico este tweak desde esta seccion (ej.
            // ya estaba On por el tab Optimizar clasico) -- el estado real sigue On y el switch
            // vuelve a marcarse solo (via UpdateTweakCardUi de arriba); el texto tiene que decir
            // eso, no afirmar un revert que no paso.
            if (status.State == TweakState.Off)
            {
                // Prompt 105: al revertir se limpia la fecha pero NO se borra la entrada.
                // TweakStateStore.Remove existe y sigue sin caller a proposito: la entrada guarda
                // el Original real del usuario, que es la unica copia que existe en todo el
                // sistema. Un Off de LeerEstadoAsync no prueba que se haya restaurado cada valor
                // (varios lectores son proxies parciales declarados, ej. el de TCP mira solo RSS),
                // asi que borrarla dejaria al usuario sin nada a lo que volver si el revert se
                // aplico a medias. Ademas mantiene el tweak en el estado 1 de reversion, que es la
                // verdad: WinBoost si sabe que habia antes.
                App.TweakState.SetAppliedAt(def.Id, null);

                refs.Status.Text       = "Revertido a su valor original.";
                refs.Status.Foreground = BrushLicFree;
                App.Logger.Log($"{def.Nombre}: revertido", "ok");
                return TweakOpResult.Exito;
            }

            refs.Status.Text = "No se revirtio: WinBoost no tiene un valor original guardado " +
                                "para este tweak (puede haber sido aplicado desde la pestaña Optimizar).";
            refs.Status.Foreground = BrushYellow;
            return TweakOpResult.Fallo("quedo aplicado despues de revertir");
        }
        catch (Exception ex)
        {
            var real = await def.LeerEstadoAsync(); // revierte el switch al estado real
            AdjustActiveTweaksCache(def.Id, real.State);
            UpdateTweakCardUi(def.Id, real);
            refs.Status.Text       = $"Error al revertir: {ex.Message}";
            refs.Status.Foreground = BrushRed;
            return TweakOpResult.Fallo(ex.Message);
        }
    }

    // Prompt 105, Tarea B: reemplaza al no-op silencioso. Se llama en vez de RevertirAsync cuando
    // el tweak esta en estado 2 o 3, o sea cuando revertir no haria absolutamente nada.
    //
    // MECANISMO DE AVISO ELEGIDO: MessageBox, el mismo que ya usa ResetTweakToDefaultAsync desde el
    // prompt 71 para el caso hermano. No se invento un dialogo nuevo, y se descartaron los otros
    // dos mecanismos que existen en la app por motivos concretos: ShowToast es efimero y ademas no
    // puede OFRECER una accion (no tiene botones), que es justo lo que hace falta en el estado 2; y
    // ConfirmOptimizationDialog es una ventana propia atada al plan de Limpieza (lista de items +
    // resumen), no un aviso generico -- reusarla obligaria a inventarle un modo "solo texto".
    private async Task ExplicarReversionImposibleAsync(
        TweakDefinition def,
        (Wpf.Ui.Controls.ToggleSwitch Switch, TextBlock Status, FrameworkElement? ResetPanel) refs)
    {
        // Primero devolver el switch a la realidad: el usuario lo apago, pero nada se revirtio. Se
        // relee el estado real en vez de forzar On a mano, que es el principio de siempre del
        // registro (la fuente de verdad nunca es el store, siempre LeerEstadoAsync).
        var real = await def.LeerEstadoAsync();
        AdjustActiveTweaksCache(def.Id, real.State);
        UpdateTweakCardUi(def.Id, real);

        // Si el estado real ya NO es On, alguien lo revirtio por fuera de WinBoost entre el barrido
        // y este click: no hay nada que explicar y el mensaje seria falso. La UI ya quedo bien.
        if (real.State != TweakState.On) return;

        bool hayDefault = TweakRegistry.EstadoReversion(def) == TweakRegistry.ReversionEstado.SinOriginalConDefault;

        if (hayDefault)
        {
            // Estado 2: se explica y se ofrece la accion que SI existe, en un solo dialogo. Si
            // acepta, se salta la confirmacion propia del reset -- este texto ya la contiene.
            var r = System.Windows.MessageBox.Show(
                $"No se puede revertir \"{def.Nombre}\".\n\n" + TextoVueltaConDefault +
                "\n\nQueres escribir ahora el valor de fabrica de Windows?",
                "WinBoost - No hay un valor original guardado",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (r == MessageBoxResult.Yes)
            {
                await ResetTweakToDefaultAsync(def, confirmar: false);
                return;
            }
            refs.Status.Text = "No se revirtio: no hay un valor original guardado. La opcion disponible " +
                               "es restablecer el valor de fabrica de Windows.";
        }
        else
        {
            // Estado 3: se informa y no se ofrece nada, porque no hay nada que ofrecer.
            System.Windows.MessageBox.Show(
                $"No se puede revertir \"{def.Nombre}\".\n\n" + TextoVueltaSinNada,
                "WinBoost - Sin vuelta atras automatica",
                MessageBoxButton.OK, MessageBoxImage.Information);

            refs.Status.Text = "No se revirtio: no hay un valor original guardado ni un default de " +
                               "Windows confiable para este tweak.";
        }

        refs.Status.Foreground = BrushYellow;
        App.Logger.Log($"{def.Nombre}: revertir no es posible (sin valor original capturado)", "skip");
    }

    // "Restablecer a default de Windows" (prompt 71): accion NUEVA, separada de "Revertir". La UI
    // la ofrece solo cuando def.RestablecerDefaultAsync != null (uno de los 20 "Seguro") + el tweak
    // esta On + no hay Original capturado -- o sea, el ESTADO 2 de reversion del prompt 105. NO
    // escribe nada en TweakStateStore: el ciclo normal de captura-en-el-primer-toggle sigue igual.
    //
    // Prompt 105: "confirmar" existe para no encadenar DOS MessageBox. Cuando se llega aca desde el
    // dialogo que corta el no-op al intentar revertir, ese dialogo ya trae el mismo aviso completo y
    // el usuario ya dijo que si; volver a preguntar lo mismo seria ruido.
    private async Task<TweakOpResult> ResetTweakToDefaultAsync(TweakDefinition def, bool confirmar = true)
    {
        if (def.RestablecerDefaultAsync is null)
            return TweakOpResult.Fallo("no tiene un valor de fabrica implementado"); // defensa
        if (!_tweakCardRefs.TryGetValue(def.Id, out var refs))
            return TweakOpResult.Fallo("la card del tweak no esta construida");

        if (confirmar)
        {
            var confirm = System.Windows.MessageBox.Show(
                $"Se va a escribir el valor de fabrica de Windows para \"{def.Nombre}\".\n\n" +
                "Esto NO restaura la configuracion que tenias antes en este equipo (WinBoost no la " +
                "guardo) -- es el valor predeterminado de Windows, que puede o no coincidir con lo " +
                "que tenias.\n\nContinuar?",
                "WinBoost - Restablecer a default de Windows",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return TweakOpResult.Fallo("cancelado por el usuario");
        }

        // Los dos disparadores del reset -- el panel de la card ancha de Network (refs.ResetPanel)
        // y el boton del pie de la ficha (btnTwkDetReset) -- se deshabilitan mientras la accion
        // corre. Para las cards compactas de Tweaks refs.ResetPanel ya es null desde el prompt 104:
        // su boton se mudo a la ficha, y la ficha es el unico camino que llega aca en ese tab.
        if (refs.ResetPanel is not null) refs.ResetPanel.IsEnabled = false;
        btnTwkDetReset.IsEnabled = false;
        try
        {
            await def.RestablecerDefaultAsync();
            var status = await def.LeerEstadoAsync();
            AdjustActiveTweaksCache(def.Id, status.State); // antes de UpdateTweakCardUi
            UpdateTweakCardUi(def.Id, status);             // si quedo Off, oculta el panel de reset

            if (status.State != TweakState.On) // Off, o NoAplicable -- en ambos casos ya no esta activo
            {
                refs.Status.Text = def.RequiereReinicio
                    ? "Restablecido al valor de fabrica de Windows. Reinicia el equipo para que tenga efecto completo."
                    : "Restablecido al valor de fabrica de Windows.";
                refs.Status.Foreground = def.RequiereReinicio ? BrushYellow : BrushLicFree;
                App.Logger.Log($"{def.Nombre}: restablecido a default de Windows", "ok");
                return TweakOpResult.Exito;
            }
            else
            {
                // Se escribio el default pero el tweak sigue figurando activo (ej. una clave HKLM
                // protegida que no se pudo tocar) -- decirlo, no afirmar un exito que no paso.
                refs.Status.Text = "Se escribio el valor de fabrica de Windows, pero el tweak sigue figurando como activo. " +
                                    "Revisa la consola.";
                refs.Status.Foreground = BrushYellow;
                App.Logger.Log($"{def.Nombre}: restablecer a default no dejo el tweak en Off", "err");
                return TweakOpResult.Fallo("se escribio el default pero el tweak sigue activo");
            }
        }
        catch (Exception ex)
        {
            var real = await def.LeerEstadoAsync();
            AdjustActiveTweaksCache(def.Id, real.State);
            UpdateTweakCardUi(def.Id, real);
            refs.Status.Text       = $"Error al restablecer: {ex.Message}";
            refs.Status.Foreground = BrushRed;
            return TweakOpResult.Fallo(ex.Message);
        }
        finally
        {
            if (refs.ResetPanel is not null) refs.ResetPanel.IsEnabled = true;
            btnTwkDetReset.IsEnabled = true;
        }
    }

    // Info de componentes (overlay System Info, Home).
    // Mirror de New-InfoRow del PS1 (label 160px + valor). La fila de HAGS aca es
    // SOLO informativa; el toggle de activar/desactivar HAGS vive en la seccion Tweaks
    // (prompt 56 -- antes vivia en la pestana Tuning Avanzado, ya retirada).
    private void RenderComponentsInfo(ExtendedSystemInfo i)
    {
        icComponentsInfo.Items.Clear();
        string cores   = $"{i.CpuCores} nucleos / {i.CpuThreads} hilos";
        string cache   = i.CpuCacheMB > 0 ? $"{i.CpuCacheMB} MB L3" : "N/D";
        string ramSpd  = i.RamSpeedMHz > 0 ? $"{i.RamSpeedMHz} MHz" : "N/D";
        string ramSlot = i.RamSlots > 0 ? $"{i.RamUsedSlots} / {i.RamSlots} slots usados"
                                        : $"{i.RamUsedSlots} modulos";
        string vram    = i.GpuVramMB > 0 ? $"{i.GpuVramMB} MB ({Math.Round(i.GpuVramMB / 1024, 1)} GB)" : "N/D";
        string drv     = string.IsNullOrEmpty(i.GpuDriver) ? "N/D" : i.GpuDriver;
        string hags    = App.Tuning.GetHagsState() ? "Si (activo)" : "No (inactivo)";

        AddInfoRow("CPU - Nucleos/Hilos:", cores);
        AddInfoRow("CPU - Cache L3:",      cache);
        AddInfoRow("RAM - Velocidad:",     ramSpd);
        AddInfoRow("RAM - Slots:",         ramSlot);
        AddInfoRow("GPU:",                 i.GpuName);
        AddInfoRow("GPU - VRAM:",          vram);
        AddInfoRow("GPU - Driver:",        drv);
        AddInfoRow("HAGS:",                hags);
    }

    private void AddInfoRow(string label, string val)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var l = new TextBlock
        {
            Text = label, FontSize = 12,
            Foreground = (System.Windows.Media.Brush)FindResource("BrushFgMuted"),
        };
        var v = new TextBlock
        {
            Text = val, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = (System.Windows.Media.Brush)FindResource("BrushFg1"),
        };
        Grid.SetColumn(v, 1);
        g.Children.Add(l);
        g.Children.Add(v);
        icComponentsInfo.Items.Add(g);
    }

    // Carga la info de componentes en la tab Info. La info extendida (WMI) se lee
    // una sola vez y se cachea; cada vez que se entra a la tab se re-renderiza desde
    // la cache para reflejar el estado actual de HAGS (que puede cambiarse en Tuning).
    private async Task LoadComponentsInfoAsync()
    {
        if (_extendedInfo == null)
        {
            _extendedInfo = await App.Tuning.GetExtendedInfoAsync();
        }
        RenderComponentsInfo(_extendedInfo);
    }

    // ── Limpieza del Driver Store (seccion Limpieza desde el prompt 75; antes en Herramientas) ──
    // El XAML (btnScanDrvStore/btnDriverBackup/btnDriverDelete/lblDriverStatus/drvListScroll/
    // icDrvStore) se movio de Herramientas a Limpieza en el prompt 75. Estos handlers y BuildDriverRow
    // no cambiaron -- TuningService sigue siendo el servicio que hace el trabajo real.

    // Mirror del btnScanDrivers (sin Start-Job: ScanObsoleteDriversAsync corre en Task.Run).
    private async Task ScanObsoleteDriversAsync()
    {
        btnScanDrvStore.IsEnabled  = false;
        btnScanDrvStore.Content    = "Escaneando...";
        lblDriverStatus.Text       = "Ejecutando pnputil /enum-drivers...";
        lblDriverStatus.Foreground = BrushLicFree;
        icDrvStore.Items.Clear();
        _driverChecks.Clear();
        drvListScroll.Visibility = Visibility.Collapsed;

        try
        {
            var pkgs        = await App.Tuning.ScanObsoleteDriversAsync();
            _driverPackages = pkgs;
            icDrvStore.Items.Clear();
            _driverChecks.Clear();

            if (pkgs.Count == 0)
            {
                lblDriverStatus.Text       = "No se encontraron drivers obsoletos en el Driver Store.";
                lblDriverStatus.Foreground = BrushGreen;
                btnDriverBackup.IsEnabled  = false;
                drvListScroll.Visibility   = Visibility.Collapsed;
            }
            else
            {
                foreach (var pkg in pkgs) icDrvStore.Items.Add(BuildDriverRow(pkg));
                lblDriverStatus.Text       = $"{pkgs.Count} driver(s) obsoleto(s) encontrado(s). Haz backup antes de eliminar.";
                lblDriverStatus.Foreground = BrushYellow;
                btnDriverBackup.IsEnabled  = true;
                drvListScroll.Visibility   = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            lblDriverStatus.Text       = $"Error al escanear: {ex.Message}";
            lblDriverStatus.Foreground = BrushRed;
        }
        finally
        {
            btnScanDrvStore.IsEnabled = true;
            btnScanDrvStore.Content   = "Escanear drivers";
        }
    }

    private Border BuildDriverRow(DriverPackage pkg)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });

        var chk = new CheckBox { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        _driverChecks.Add(chk);

        var name = new TextBlock
        {
            Text = $"{pkg.PublishedName}  {pkg.OriginalName}", FontSize = 11,
            Foreground = BrushDriverName, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(name, 1);

        var ver = new TextBlock
        {
            Text = pkg.DriverVersion, FontSize = 10, Foreground = BrushLicFree,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(ver, 2);

        var date = new TextBlock
        {
            Text = pkg.DriverDate, FontSize = 10, Foreground = BrushDriverDate,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(date, 3);

        grid.Children.Add(chk);
        grid.Children.Add(name);
        grid.Children.Add(ver);
        grid.Children.Add(date);

        return new Border
        {
            Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 2),
            Background = BrushRowBg, CornerRadius = new CornerRadius(4), Child = grid,
        };
    }

    // Mirror del btnDriverBackup (Export-WindowsDriver).
    private async Task ExportDriverBackupAsync()
    {
        btnDriverBackup.IsEnabled  = false;
        btnDriverBackup.Content    = "Exportando...";
        lblDriverStatus.Text       = "Exportando backup de drivers...";
        lblDriverStatus.Foreground = BrushLicFree;
        try
        {
            string dir = await App.Tuning.ExportDriverBackupAsync();
            _driverBackupDone          = true;
            btnDriverDelete.IsEnabled  = true;
            lblDriverStatus.Text       = $"Backup exportado a: {dir}";
            lblDriverStatus.Foreground = BrushGreen;
            App.Logger.Log($"Driver backup exportado: {dir}", "ok");
        }
        catch (Exception ex)
        {
            lblDriverStatus.Text       = $"Error al exportar backup: {ex.Message}";
            lblDriverStatus.Foreground = BrushRed;
            btnDriverBackup.IsEnabled  = true;
        }
        finally { btnDriverBackup.Content = "Exportar backup de drivers"; }
    }

    // Mirror del btnDriverDelete (pnputil /delete-driver, requiere backup previo).
    private async Task DeleteSelectedDriversAsync()
    {
        if (!_driverBackupDone) return;

        var toDelete = new List<DriverPackage>();
        for (int i = 0; i < _driverPackages.Count && i < _driverChecks.Count; i++)
            if (_driverChecks[i].IsChecked == true) toDelete.Add(_driverPackages[i]);

        if (toDelete.Count == 0)
        {
            lblDriverStatus.Text       = "Selecciona al menos un driver para eliminar.";
            lblDriverStatus.Foreground = BrushYellow;
            return;
        }

        btnDriverDelete.IsEnabled = false;
        int ok = 0, fail = 0;
        foreach (var pkg in toDelete)
        {
            if (await App.Tuning.DeleteDriverAsync(pkg.PublishedName))
            { ok++; App.Logger.Log($"Driver eliminado: {pkg.PublishedName} ({pkg.OriginalName})", "ok"); }
            else
            { fail++; App.Logger.Log($"No se pudo eliminar {pkg.PublishedName}", "err"); }
        }

        lblDriverStatus.Text       = $"{ok} eliminado(s) correctamente. {fail} error(es). Ejecuta 'Escanear' para actualizar la lista.";
        lblDriverStatus.Foreground = fail == 0 ? BrushGreen : BrushYellow;
        _driverBackupDone          = false;
    }

    // ── Liberador de RAM (4.5) ───────────────────────────────────────────────

    // Mirror de Update-RAMDisplay del PS1.
    private async Task UpdateRamDisplayAsync()
    {
        try
        {
            var info = await App.Ram.GetRamInfoAsync();
            lblRAMTotal.Text = $"{info.TotalGb} GB";
            lblRAMUsed.Text  = $"{info.UsedGb} GB";
            lblRAMFree.Text  = $"{info.FreeGb} GB";
        }
        catch { }
    }

    // Mirror del Add_Click de btnFreeRAM del PS1.
    private async Task FreeRamAsync()
    {
        btnFreeRAM.IsEnabled   = false;
        lblRAMFreeStatus.Text  = "Liberando procesos...";
        try
        {
            var result = await App.Ram.FreeRamAsync();

            string sign = result.WorkingSetFreedMb >= 0 ? "+" : "";
            App.Logger.Log(
                $"Working Set liberado: {sign}{result.WorkingSetFreedMb} MB ({result.ProcessCount} procesos)", "ok");

            if (result.StandbyPurged)
                App.Logger.Log(
                    $"Standby List purgada: +{result.StandbyFreedMb} MB adicionales liberados", "ok");
            else
                App.Logger.Log("Purga de Standby List omitida (requiere admin)", "skip");

            await UpdateRamDisplayAsync();

            double totalMb     = result.WorkingSetFreedMb + result.StandbyFreedMb;
            string standbyInfo = result.StandbyFreedMb > 0 ? $" + {result.StandbyFreedMb} MB standby" : "";
            lblRAMFreeStatus.Text =
                $"Completado  |  +{result.WorkingSetFreedMb} MB Working Set{standbyInfo}" +
                $"  |  Total: +{totalMb} MB  |  {result.ProcessCount} procesos";
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error al liberar RAM: {ex.Message}", "err");
            lblRAMFreeStatus.Text = "Error - ver consola";
        }
        finally { btnFreeRAM.IsEnabled = true; }
    }

    // ── Startup manager (4.2) ────────────────────────────────────────────────

    // Mirror de Load-StartupItems + Render-StartupItems del PS1.
    private async Task RefreshStartupAsync()
    {
        btnRefreshStartup.IsEnabled = false;
        lblStartupStatus.Text       = "Actualizando...";
        try
        {
            _startupItems = await App.StartupMgr.GetStartupItemsAsync();
            RenderStartupItems(_startupItems);
            lblStartupStatus.Text = "Lista actualizada";
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error en arranque: {ex.Message}", "err");
            lblStartupStatus.Text = "Error - ver consola";
        }
        finally { btnRefreshStartup.IsEnabled = true; }
    }

    // Mirror de Render-StartupItems del PS1.
    // Grid 5 columnas: Estado-badge(80) | Nombre(180) | Origen-badge(75) | Ruta(Star) | Toggle(95)
    private void RenderStartupItems(IReadOnlyList<StartupItem> items)
    {
        icStartup.Items.Clear();

        var styleOn  = (Style)FindResource("BtnToggleOn");
        var styleOff = (Style)FindResource("BtnToggleOff");

        foreach (var item in items)
        {
            var rowBdr = new Border
            {
                Padding         = new Thickness(12, 5, 12, 5),
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush     = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(75) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });

            // Col 0 — Badge estado
            var stateBdr = new Border
            {
                CornerRadius        = new CornerRadius(3),
                Padding             = new Thickness(6, 2, 6, 2),
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Background          = new SolidColorBrush(item.Enabled
                    ? Color.FromRgb(0x0A, 0x2A, 0x0A)
                    : Color.FromRgb(0x22, 0x22, 0x22)),
                Child = new TextBlock
                {
                    Text       = item.Enabled ? "Activo" : "Inactivo",
                    FontSize   = 10,
                    Foreground = item.Enabled ? BrushGreen : BrushGray,
                },
            };
            Grid.SetColumn(stateBdr, 0);

            // Col 1 — Nombre
            var nameTxt = new TextBlock
            {
                Text              = item.Name,
                FontSize          = 12,
                Foreground        = new SolidColorBrush(Color.FromRgb(0xD3, 0xD3, 0xD3)),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming      = TextTrimming.CharacterEllipsis,
                Margin            = new Thickness(0, 0, 6, 0),
            };
            Grid.SetColumn(nameTxt, 1);

            // Col 2 — Badge origen
            var srcBdr = new Border
            {
                CornerRadius        = new CornerRadius(3),
                Padding             = new Thickness(5, 2, 5, 2),
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Background          = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x2A)),
                Child = new TextBlock
                {
                    Text       = item.Source,
                    FontSize   = 10,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x77, 0x88, 0xAA)),
                },
            };
            Grid.SetColumn(srcBdr, 2);

            // Col 3 — Ruta
            var pathTxt = new TextBlock
            {
                Text              = item.Path,
                FontSize          = 11,
                Foreground        = new SolidColorBrush(Color.FromRgb(0x44, 0x44, 0x44)),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming      = TextTrimming.CharacterEllipsis,
                Margin            = new Thickness(8, 0, 8, 0),
            };
            Grid.SetColumn(pathTxt, 3);

            // Col 4 — Boton toggle
            var toggleBtn = new Button
            {
                Content             = item.Enabled ? "Deshabilitar" : "Habilitar",
                Style               = item.Enabled ? styleOn : styleOff,
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            };
            var captured = item;
            toggleBtn.Click += async (_, _) => await ToggleStartupItemAsync(captured);
            Grid.SetColumn(toggleBtn, 4);

            grid.Children.Add(stateBdr);
            grid.Children.Add(nameTxt);
            grid.Children.Add(srcBdr);
            grid.Children.Add(pathTxt);
            grid.Children.Add(toggleBtn);

            rowBdr.Child = grid;
            icStartup.Items.Add(rowBdr);
        }

        int total   = items.Count;
        int activos = items.Count(i => i.Enabled);
        lblStartupCount.Text = $"{total} programas en total  |  {activos} activos  |  {total - activos} deshabilitados";
    }

    // Mirror de Toggle-StartupItem del PS1.
    private async Task ToggleStartupItemAsync(StartupItem item)
    {
        try
        {
            bool newState = await App.StartupMgr.ToggleAsync(item);
            lblStartupStatus.Text = $"{(newState ? "Habilitado" : "Deshabilitado")}: {item.Name}";
            if (_startupItems != null) RenderStartupItems(_startupItems);
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error en arranque: {ex.Message}", "err");
            lblStartupStatus.Text = "Error - ver consola";
        }
    }

    // ── Bloatware (4.1) ──────────────────────────────────────────────────────

    // Mirror de Start-BloatScan del PS1 (modulo 4B).
    private async Task ScanBloatwareAsync()
    {
        btnScanBloat.IsEnabled   = false;
        btnRemoveBloat.IsEnabled = false;
        lblBloatStatus.Text      = "Escaneando...";
        lblBloatCount.Text       = "...";
        lblBloatMB.Text          = "...";

        try
        {
            var list    = await App.Bloatware.GetBloatwareListAsync();
            _bloatList  = list;
            var summary = App.Bloatware.GetSummary(list);

            lblBloatCount.Text   = $"{summary.Count}";
            lblBloatMB.Text      = $"{summary.TotalMB}";
            lblBloatSafe.Text    = $"{summary.SafeCount}";
            lblBloatCaution.Text = $"{summary.CautionCount}";

            bool wingetOk = await Task.Run(() => App.Bloatware.IsWingetAvailable());
            lblBloatWinget.Text = wingetOk
                ? "winget disponible"
                : "winget no detectado - apps Win32/OEM no escaneadas";

            string filter = GetBloatFilterText();
            RenderBloatItems(list, filter);

            lblBloatStatus.Text = summary.Count == 0
                ? "Sin bloatware detectado"
                : "Escaneo completado";
        }
        catch (Exception ex)
        {
            App.Logger.Log($"Error en escaneo bloatware: {ex.Message}", "err");
            lblBloatStatus.Text = "Error - ver consola";
        }
        finally { btnScanBloat.IsEnabled = true; }
    }

    // Mirror de Render-BloatItems del PS1 (modulo 4B).
    // Grid 6 columnas: Checkbox(32) | Nombre(Star) | Categoria(100) | Metodo(70) | MB(75) | Riesgo(80)
    private void RenderBloatItems(IReadOnlyList<DetectedApp> list, string filterCategory)
    {
        icBloat.Items.Clear();
        _bloatChecks.Clear();

        var filtered = filterCategory == "Todas las categorias"
            ? list
            : (IReadOnlyList<DetectedApp>)list
                .Where(a => a.Category == filterCategory)
                .ToList();

        if (filtered.Count == 0)
        {
            icBloat.Items.Add(new TextBlock
            {
                Text         = list.Count == 0
                    ? "✓  Sistema limpio — No se detecto bloatware instalado en este equipo."
                    : "Sin apps en esta categoria.",
                Foreground   = BrushGreen,
                FontSize     = 12,
                Margin       = new Thickness(8, 16, 8, 16),
                TextWrapping = TextWrapping.Wrap,
            });
            btnRemoveBloat.IsEnabled = false;
            lblBloatSelected.Text    = "0 apps seleccionadas  |  0 MB estimados";
            return;
        }

        for (int i = 0; i < filtered.Count; i++)
        {
            var app = filtered[i];
            int idx = i;

            var rowBdr = new Border
            {
                Padding         = new Thickness(14, 7, 14, 7),
                BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush     = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(75) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });

            // Col 0 — Checkbox (pre-marcado si es "safe")
            var chk = new CheckBox
            {
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                IsChecked           = app.Risk == "safe",
            };
            chk.Click += (_, _) => UpdateBloatStats();
            Grid.SetColumn(chk, 0);
            _bloatChecks[idx] = chk;

            // Col 1 — Nombre
            var nameTxt = new TextBlock
            {
                Text              = app.Name,
                FontSize          = 12,
                Foreground        = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)),
                TextTrimming      = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin            = new Thickness(0, 0, 8, 0),
            };
            Grid.SetColumn(nameTxt, 1);

            // Col 2 — Badge categoria
            var (catFg, catBg) = app.Category switch
            {
                "Juegos"       => (Color.FromRgb(0x00, 0xC8, 0xFF), Color.FromRgb(0x0D, 0x1F, 0x2D)),
                "Comunicacion" => (Color.FromRgb(0xA8, 0x55, 0xF7), Color.FromRgb(0x1A, 0x0D, 0x2D)),
                "Telemetria"   => (Color.FromRgb(0xEF, 0x44, 0x44), Color.FromRgb(0x2A, 0x0A, 0x0A)),
                "OEM"          => (Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0x2A, 0x1A, 0x00)),
                _              => (Color.FromRgb(0x88, 0x88, 0x88), Color.FromRgb(0x1A, 0x1A, 0x1A)),
            };
            var catBdr = new Border
            {
                CornerRadius      = new CornerRadius(3),
                Padding           = new Thickness(6, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Background        = new SolidColorBrush(catBg),
                Child             = new TextBlock
                {
                    Text       = app.Category,
                    FontSize   = 10,
                    Foreground = new SolidColorBrush(catFg),
                },
            };
            Grid.SetColumn(catBdr, 2);

            // Col 3 — Badge metodo de remocion
            var (methodFg, methodLabel) = app.Method switch
            {
                "appx"        => (Color.FromRgb(0x55, 0x55, 0x55), "AppX"),
                "winget"      => (Color.FromRgb(0x22, 0xC5, 0x5E), "winget"),
                "appx+winget" => (Color.FromRgb(0x00, 0xC8, 0xFF), "AppX+wg"),
                _             => (Color.FromRgb(0x55, 0x55, 0x55), app.Method),
            };
            var mthBdr = new Border
            {
                CornerRadius        = new CornerRadius(3),
                Padding             = new Thickness(5, 2, 5, 2),
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                Background          = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
                Child               = new TextBlock
                {
                    Text       = methodLabel,
                    FontSize   = 10,
                    Foreground = new SolidColorBrush(methodFg),
                },
            };
            Grid.SetColumn(mthBdr, 3);

            // Col 4 — Espacio estimado
            var mbTxt = new TextBlock
            {
                Text              = $"~{app.EstimateMB} MB",
                FontSize          = 11,
                Foreground        = new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(mbTxt, 4);

            // Col 5 — Badge riesgo
            bool   isSafe   = app.Risk == "safe";
            var    riskFg   = isSafe ? Color.FromRgb(0x22, 0xC5, 0x5E) : Color.FromRgb(0xF5, 0x9E, 0x0B);
            var    riskBg   = isSafe ? Color.FromRgb(0x0A, 0x2A, 0x0A) : Color.FromRgb(0x2A, 0x1A, 0x00);
            string riskLbl  = isSafe ? "Seguro" : "Precaucion";
            var riskBdr = new Border
            {
                CornerRadius        = new CornerRadius(3),
                Padding             = new Thickness(7, 2, 7, 2),
                VerticalAlignment   = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Background          = new SolidColorBrush(riskBg),
                BorderBrush         = new SolidColorBrush(riskFg),
                BorderThickness     = new Thickness(1),
                Child               = new TextBlock
                {
                    Text       = riskLbl,
                    FontSize   = 10,
                    Foreground = new SolidColorBrush(riskFg),
                },
            };
            Grid.SetColumn(riskBdr, 5);

            grid.Children.Add(chk);
            grid.Children.Add(nameTxt);
            grid.Children.Add(catBdr);
            grid.Children.Add(mthBdr);
            grid.Children.Add(mbTxt);
            grid.Children.Add(riskBdr);

            rowBdr.Child = grid;
            icBloat.Items.Add(rowBdr);
        }

        UpdateBloatStats();
    }

    // Mirror de Update-BloatStats del PS1.
    private void UpdateBloatStats()
    {
        if (_bloatList == null) return;

        // Necesitamos alinear el indice de checks con la lista filtrada actual.
        // Como _bloatChecks se reconstruye en cada RenderBloatItems con indices 0..N-1
        // correspondientes a `filtered`, usamos solo lo que hay.
        int  selCount = 0;
        int  selMB    = 0;

        // Construir lista filtrada actual para acceder al EstimateMB por indice
        string filter   = GetBloatFilterText();
        var    filtered = filter == "Todas las categorias"
            ? _bloatList
            : (IReadOnlyList<DetectedApp>)_bloatList
                .Where(a => a.Category == filter)
                .ToList();

        foreach (var (idx, chk) in _bloatChecks)
        {
            if (chk.IsChecked == true && idx < filtered.Count)
            {
                selCount++;
                selMB += filtered[idx].EstimateMB;
            }
        }

        lblBloatSelected.Text    = $"{selCount} app(s) seleccionada(s)  |  ~{selMB} MB estimados";
        btnRemoveBloat.IsEnabled = selCount > 0;
    }

    // Selecciona solo los items marcados como "safe" en la vista actual.
    // Mirror de btnBloatSelAll del PS1.
    private void BloatSelectSafe()
    {
        if (_bloatList == null) return;
        string filter  = GetBloatFilterText();
        var    filtered = filter == "Todas las categorias"
            ? _bloatList
            : (IReadOnlyList<DetectedApp>)_bloatList.Where(a => a.Category == filter).ToList();

        foreach (var (idx, chk) in _bloatChecks)
        {
            if (idx < filtered.Count)
                chk.IsChecked = filtered[idx].Risk == "safe";
        }
        UpdateBloatStats();
    }

    private void BloatSelectNone()
    {
        foreach (var chk in _bloatChecks.Values)
            chk.IsChecked = false;
        UpdateBloatStats();
    }

    // Filtro de categoria: re-renderiza desde el cache.
    private void OnBloatFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_bloatList == null) return;
        if (e.Source != cboBloatFilter) return;
        RenderBloatItems(_bloatList, GetBloatFilterText());
    }

    // Texto de la categoria seleccionada en el combo.
    private string GetBloatFilterText()
    {
        try
        {
            if (cboBloatFilter.SelectedItem is ComboBoxItem item)
                return item.Content?.ToString() ?? "Todas las categorias";
        }
        catch { }
        return "Todas las categorias";
    }

    // Mirror de Invoke-RemoveBloat del PS1 (modulo 4C).
    private async Task InvokeRemoveBloatAsync()
    {
        // Gate Pro: desinstalar bloatware (5.1)
        if (LockProFeature("Desinstalar bloatware")) return;

        if (_bloatList == null || App.Worker.IsRunning) return;

        // Recopilar items seleccionados en el orden del filtro actual
        string filter  = GetBloatFilterText();
        var    filtered = filter == "Todas las categorias"
            ? _bloatList
            : (IReadOnlyList<DetectedApp>)_bloatList.Where(a => a.Category == filter).ToList();

        var toRemove = _bloatChecks
            .Where(kv => kv.Value.IsChecked == true && kv.Key < filtered.Count)
            .OrderBy(kv => kv.Key)
            .Select(kv => filtered[kv.Key])
            .ToList();

        if (toRemove.Count == 0) return;

        // Separar seguros y de precaucion para el mensaje de confirmacion
        var safeItems    = toRemove.Where(a => a.Risk == "safe").ToList();
        var cautionItems = toRemove.Where(a => a.Risk == "caution").ToList();
        int totalMB      = toRemove.Sum(a => a.EstimateMB);

        string confirmMsg =
            $"Vas a desinstalar {toRemove.Count} app(s):\n" +
            $"  Seguras:    {safeItems.Count}\n" +
            $"  Precaucion: {cautionItems.Count}\n" +
            $"  Espacio estimado: ~{totalMB} MB\n\n";

        if (cautionItems.Count > 0)
        {
            confirmMsg += "Apps marcadas como Precaucion:\n";
            foreach (var a in cautionItems) confirmMsg += $"  - {a.Name}\n";
            confirmMsg += "\n";
        }
        confirmMsg += "Esta accion no es facilmente reversible.\nContinuar?";

        var confirm = System.Windows.MessageBox.Show(
            confirmMsg,
            "WinBoost - Desinstalar bloatware",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        // Deshabilitar UI y abrir el overlay de consola en modo operacion (fix 27)
        btnScanBloat.IsEnabled    = false;
        btnRemoveBloat.IsEnabled  = false;
        btnBloatSelAll.IsEnabled  = false;
        btnBloatSelNone.IsEnabled = false;
        OpenConsoleOverlay(running: true); // era SetActiveNav(5); "Detener" cancela via App.Worker

        // Guardar backup de lo que se va a eliminar
        if (App.Backup.ActiveSession is { } sessionPath)
            App.Bloatware.SaveBloatBackup(sessionPath, toRemove);
        else
        {
            App.Backup.NewBackupSession();
            if (App.Backup.ActiveSession is { } sp2)
                App.Bloatware.SaveBloatBackup(sp2, toRemove);
        }

        App.Logger.Log("DESINSTALACION DE BLOATWARE", "head");
        App.Logger.Log($"{toRemove.Count} app(s) seleccionadas - ~{totalMB} MB estimados", "info");

        int okCount   = 0;
        int failCount = 0;

        await App.Worker.RunAsync(async ct =>
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var app = toRemove[i];
                int pct = (int)Math.Round((i + 1.0) / toRemove.Count * 100);
                App.Progress?.Set(pct, $"Desinstalando: {app.Name}...");
                App.Logger.Log($"Desinstalando: {app.Name}", "info");

                var res = await App.Bloatware.RemoveAppAsync(app, ct);
                if (res.Ok)
                {
                    App.Logger.Log($"{app.Name} - {res.Message}", "ok");
                    okCount++;
                }
                else
                {
                    App.Logger.Log($"{app.Name} - {res.Message}", "err");
                    failCount++;
                }
            }
        },
        startMsg: "Iniciando desinstalacion de bloatware...",
        doneMsg:  $"Desinstalacion completada: {okCount} ok  {failCount} fallidos");

        App.Progress?.Set(100, "Desinstalacion completada");
        App.Logger.Log(
            $"Desinstalacion completada: {okCount} ok  {failCount} fallidos",
            failCount == 0 ? "ok" : "err");

        ConsoleOperationCompleted(); // fix 27: oculta "Detener", habilita "Cerrar", chip Completado

        // Rehabilitar UI
        btnScanBloat.IsEnabled    = true;
        btnBloatSelAll.IsEnabled  = true;
        btnBloatSelNone.IsEnabled = true;

        // Re-escanear automaticamente para reflejar cambios
        SetActiveNav(3); // Bloatware (era 4, prompt 66)
        await ScanBloatwareAsync();

        string resultMsg = okCount > 0
            ? $"Desinstalacion completada.\n\n{okCount} app(s) eliminadas correctamente." +
              (failCount > 0 ? $"\n{failCount} fallaron - revisa la consola para detalles." : "")
            : "No se pudo desinstalar ninguna app.\nRevisa la consola para ver los detalles de cada error.";

        System.Windows.MessageBox.Show(
            resultMsg,
            okCount > 0 ? "WinBoost - Bloatware eliminado" : "WinBoost - Error en desinstalacion",
            MessageBoxButton.OK,
            okCount > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    // Confirmación + kill (mirror del Add_Click del killBtn en PS1).
    private async Task OnKillProcessAsync(int pid, string name)
    {
        var confirm = System.Windows.MessageBox.Show(
            $"Terminar el proceso '{name}' (PID {pid})?\n\nLos datos no guardados se perderan.",
            "WinBoost - Terminar proceso",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        var result = await App.Processes.StopProcessAsync(pid);
        if (result.Ok)
        {
            App.Logger.Log(result.Message, "ok");
            await RefreshProcessListAsync();
        }
        else
        {
            App.Logger.Log(result.Message, "err");
            System.Windows.MessageBox.Show(result.Message, "WinBoost - Error",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
