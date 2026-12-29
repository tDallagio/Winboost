using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinBoost.Services;

namespace WinBoost;

public partial class ConfirmOptimizationDialog : Window
{
    private static readonly SolidColorBrush _brushCategory = new(Color.FromRgb(0x00, 0xC8, 0xFF));
    private static readonly SolidColorBrush _brushLabel    = new(Color.FromRgb(0xCC, 0xCC, 0xCC));
    private static readonly SolidColorBrush _brushDetail   = new(Color.FromRgb(0x66, 0x66, 0x66));
    private static readonly SolidColorBrush _brushHighImp  = new(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush _brushMidImp   = new(Color.FromRgb(0x88, 0x88, 0x88));

    static ConfirmOptimizationDialog()
    {
        _brushCategory.Freeze();
        _brushLabel.Freeze();
        _brushDetail.Freeze();
        _brushHighImp.Freeze();
        _brushMidImp.Freeze();
    }

    // Prompt 106: el dialogo pasa a servir a DOS familias de llamadores -- el plan de Limpieza
    // (unico caller hasta ahora) y las tres acciones en masa del tab Tweaks. Todo lo nuevo es
    // OPCIONAL y por defecto se comporta exactamente igual que antes, asi que RunLimpiezaAsync no
    // cambio ni una linea. Se reuso este dialogo en vez de construir uno nuevo porque ya resuelve
    // lo que el prompt pide como requisito central: recibe una lista de acciones con categoria,
    // etiqueta, detalle e impacto, agrupa por categoria y destaca las de impacto alto.
    //
    // Lo unico que no encajaba era el texto fijo, que en un dialogo de tweaks habria sido falso:
    // el titulo y el boton decian "optimizacion", el resumen decia "se aplicaran N acciones"
    // (invalido para "Restablecer todo") y el pie afirmaba que los cambios se revierten desde
    // Historial, cosa que NO es cierta para los tweaks (se revierten de a uno desde su propia
    // card o ficha). Por eso los cuatro textos pasan a ser parametrizables, con el valor de
    // siempre como default.
    /// <param name="titulo">Barra de titulo. null = "Confirmar optimizacion".</param>
    /// <param name="textoConfirmar">Boton primario. null = "Ejecutar optimizacion".</param>
    /// <param name="resumen">Linea de arriba. null = el conteo generico de acciones.</param>
    /// <param name="nota">Pie chico. null = la nota de Historial.</param>
    /// <param name="noTocados">Items que NO se van a tocar, informados aparte de la lista.</param>
    /// <param name="tituloNoTocados">Encabezado de ese bloque.</param>
    public ConfirmOptimizationDialog(
        IReadOnlyList<PlanAction> plan,
        string? titulo          = null,
        string? textoConfirmar  = null,
        string? resumen         = null,
        string? nota            = null,
        IReadOnlyList<string>? noTocados = null,
        string? tituloNoTocados = null)
    {
        InitializeComponent();

        if (titulo         is not null) { lblDlgTitulo.Text = titulo; Title = titulo; }
        if (textoConfirmar is not null) btnConfirm.Content  = textoConfirmar;
        if (nota           is not null) lblDisclaimer.Text  = nota;

        if (noTocados is { Count: > 0 })
        {
            lblNoTocadosTitulo.Text  = tituloNoTocados ?? "No se van a tocar";
            lblNoTocados.Text        = string.Join(" · ", noTocados);
            panelNoTocados.Visibility = Visibility.Visible;
        }

        PopulatePlan(plan, resumen);
    }

    private void PopulatePlan(IReadOnlyList<PlanAction> plan, string? resumen)
    {
        // ── Contador ─────────────────────────────────────────────────────────
        int n = plan.Count;
        lblActionCount.Text = resumen ?? (n == 0
            ? "No hay acciones seleccionadas."
            : $"Se aplicaran {n} {(n == 1 ? "accion" : "acciones")} en tu sistema.");

        // ── Acciones de impacto alto ──────────────────────────────────────────
        var high = plan.Where(a => a.Impact == "high").ToList();
        if (high.Any())
        {
            lblHighImpact.Text = string.Join(" · ", high.Select(a => a.Label));
            panelHighImpact.Visibility = Visibility.Visible;
        }

        // ── Punto de restauracion ─────────────────────────────────────────────
        if (plan.Any(a => a.Label == "Punto de restauracion"))
            panelRestorePoint.Visibility = Visibility.Visible;

        // ── Grupos por categoria ──────────────────────────────────────────────
        // Orden fijo: Seguridad > Limpieza > Rendimiento > Privacidad > Red > Servicios
        // "Segundo plano" se sumo en el prompt 106: es una de las tres categorias reales de
        // TweakDefinition desde el corte 102, y sin esto caia al final por el fallback 99. Va
        // despues de Privacidad para que el dialogo liste en el MISMO orden que las secciones del
        // tab Tweaks (Rendimiento, Privacidad, Segundo plano). El resto no se toco: son las
        // categorias de PlanAction que usa el plan de Limpieza.
        var order = new[] { "Seguridad", "Limpieza", "Rendimiento", "Privacidad", "Segundo plano", "Red", "Servicios" };
        var groups = plan
            .GroupBy(a => a.Category)
            .OrderBy(g =>
            {
                int i = Array.IndexOf(order, g.Key);
                return i < 0 ? 99 : i;
            });

        foreach (var group in groups)
        {
            // Separador visual entre grupos
            if (spActions.Children.Count > 0)
                spActions.Children.Add(new Border { Height = 8 });

            // Header de categoria
            var header = new TextBlock
            {
                Text       = group.Key.ToUpperInvariant(),
                FontSize   = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = _brushCategory,
                Margin     = new Thickness(0, 0, 0, 4),
            };
            spActions.Children.Add(header);

            foreach (var action in group)
            {
                bool isHigh = action.Impact == "high";
                bool isMid  = action.Impact == "medium";

                // Fila de accion: icono dot + label + detail
                var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                // Col 0: dot
                var dot = new TextBlock
                {
                    Text              = "·",
                    Foreground        = isHigh ? _brushHighImp : _brushMidImp,
                    FontSize          = 13,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin            = new Thickness(0, 0, 0, 0),
                };
                Grid.SetColumn(dot, 0);

                // Col 1: label
                var lblAction = new TextBlock
                {
                    Text              = action.Label,
                    FontSize          = 11,
                    Foreground        = isHigh ? _brushHighImp : _brushLabel,
                    FontWeight        = isHigh ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Top,
                    TextTrimming      = TextTrimming.CharacterEllipsis,
                };
                Grid.SetColumn(lblAction, 1);

                // Col 2: detail
                var lblDetail = new TextBlock
                {
                    Text         = action.Detail,
                    FontSize     = 10,
                    Foreground   = _brushDetail,
                    TextWrapping = TextWrapping.Wrap,
                    Margin       = new Thickness(8, 1, 0, 0),
                };
                Grid.SetColumn(lblDetail, 2);

                row.Children.Add(dot);
                row.Children.Add(lblAction);
                row.Children.Add(lblDetail);
                spActions.Children.Add(row);
            }
        }
    }

    // ── Event handlers ────────────────────────────────────────────────────────

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnTitleDrag(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
            DragMove();
    }
}
