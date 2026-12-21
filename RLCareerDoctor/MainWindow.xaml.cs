using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using RLCareerDoctor.Core;

namespace RLCareerDoctor;

public partial class MainWindow : Window
{
    private readonly DoctorEngine _doctor = new();
    private readonly HashSet<string> _expandedIds = new();
    private AppLanguage _lang = AppLanguage.En; // Default: English
    private bool _isBusy;

    public MainWindow()
    {
        InitializeComponent();
        ApplyLanguage();
        Loaded += async (_, _) => await RunScanAsync();
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMaximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnLangEn_Click(object sender, RoutedEventArgs e) { _lang = AppLanguage.En; ApplyLanguage(); }
    private void BtnLangFr_Click(object sender, RoutedEventArgs e) { _lang = AppLanguage.Fr; ApplyLanguage(); }
    private void BtnLangAr_Click(object sender, RoutedEventArgs e) { _lang = AppLanguage.Ar; ApplyLanguage(); }

    private void BtnToggleLog_Click(object sender, RoutedEventArgs e)
    {
        LogDrawer.Visibility = LogDrawer.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BtnDiscord_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText("qblnober");
            AppendLog(T("Copied Discord username: qblnober", "Pseudo Discord copié : qblnober", "تم نسخ يوزر ديسكورد: qblnober"));
        }
        catch (Exception ex)
        {
            AppendLog($"Clipboard error: {ex.Message}");
        }
    }

    private void BtnGitHub_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/QLBNOBE/RL-Career-Doctor") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"Could not open browser: {ex.Message}");
        }
    }

    private string T(string en, string fr, string ar) => _lang switch
    {
        AppLanguage.Fr => fr,
        AppLanguage.Ar => ar,
        _ => en
    };

    private void ApplyLanguage()
    {
        var dir = _lang == AppLanguage.Ar ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        HeroContainer.FlowDirection = dir;
        ListWrapper.FlowDirection = dir;
        FooterBar.FlowDirection = dir;

        var activeBg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#282C37"));
        var activeFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F3F4F6"));
        var idleFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7C8391"));

        foreach (var (btn, target) in new[] { (BtnLangEn, AppLanguage.En), (BtnLangFr, AppLanguage.Fr), (BtnLangAr, AppLanguage.Ar) })
        {
            bool active = _lang == target;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? activeFg : idleFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        BtnScan.Content = T("Scan", "Analyser", "فحص");
        BtnFixAll.Content = T("Fix All", "Tout réparer", "إصلاح الكل");
        BtnBackup.Content = T("Backup Saves", "Sauvegarder", "نسخ المسيرة");
        BtnOpenBackups.Content = T("Backups", "Sauvegardes", "مجلد النسخ");
        BtnCopyReport.Content = T("Discord Report", "Rapport Discord", "تقرير ديسكورد");
        BtnToggleLog.Content = T("Log", "Journal", "السجل");

        if (_doctor.Results.Count > 0)
            RenderResults(_doctor.Results);
    }

    private void AppendLog(string message)
    {
        var safeMsg = DoctorEngine.Anonymize(message);
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        TxtLog.AppendText($"[{stamp}] {safeMsg}{Environment.NewLine}");
        TxtLog.ScrollToEnd();
        LblFooterStatus.Text = safeMsg;
    }

    private void SetBusy(bool busy, string? headline = null)
    {
        _isBusy = busy;
        BtnScan.IsEnabled = !busy;
        BtnFixAll.IsEnabled = !busy;
        BtnBackup.IsEnabled = !busy;
        BtnCopyReport.IsEnabled = !busy;
        ScanBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ScanBar.IsIndeterminate = busy;
        if (headline != null) LblHeadline.Text = headline;
    }

    private async void BtnScan_Click(object sender, RoutedEventArgs e) => await RunScanAsync();

    private async Task RunScanAsync()
    {
        if (_isBusy) return;
        SetBusy(true, T("Checking your setup...", "Analyse de votre configuration...", "جاري فحص الإعدادات..."));
        LblSubline.Text = T(
            "Read-only scan — no files are modified",
            "Analyse en lecture seule — aucun fichier n'est modifié",
            "فحص قراءة فقط — لا يتم تعديل أي ملف");
        AppendLog(T("Running read-only scan...", "Analyse en lecture seule...", "بدء الفحص..."));

        try
        {
            var results = await Task.Run(() => _doctor.RunAllChecksAsync());
            RenderResults(results);

            int ok = results.Count(r => r.Status == CheckStatus.Ok);
            int warn = results.Count(r => r.Status == CheckStatus.Warn);
            int err = results.Count(r => r.Status == CheckStatus.Error);
            AppendLog(T(
                $"Scan done • {ok} healthy, {warn} warnings, {err} issues",
                $"Analyse terminée • {ok} OK, {warn} avertissement(s), {err} erreur(s)",
                $"اكتمل الفحص • {ok} سليم، {warn} تنبيه، {err} خطأ"));
        }
        catch (Exception ex)
        {
            AppendLog($"Scan error: {ex.Message}");
            LblHeadline.Text = T("Scan encountered an error", "Erreur lors de l'analyse", "حدث خطأ أثناء الفحص");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void RenderResults(List<CheckResult> results)
    {
        RowsPanel.Children.Clear();

        int ok = results.Count(r => r.Status == CheckStatus.Ok);
        int warn = results.Count(r => r.Status == CheckStatus.Warn);
        int err = results.Count(r => r.Status == CheckStatus.Error);
        int fixableCount = results.Count(r => r.Fixable && r.Status != CheckStatus.Ok);

        var dotHex = err > 0 ? "#F87171" : (warn > 0 ? "#FBBF24" : "#34D399");
        var dotBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dotHex));
        HeroDot.Fill = dotBrush;
        TitleDot.Fill = dotBrush;

        if (err == 0 && warn == 0)
        {
            LblHeadline.Text = T("Everything looks healthy", "Tout est en ordre", "كل شيء سليم وجاهز للعب");
            LblSubline.Text = T(
                $"All {ok} of {results.Count} checks passed — click any row to inspect details.",
                $"Les {ok} vérifications sur {results.Count} ont réussi — cliquez sur une ligne pour les détails.",
                $"اجتاز جهازك جميع الفحوصات ({ok} من {results.Count}) بنجاح — اضغط على أي سطر لعرض التفاصيل.");
        }
        else
        {
            LblHeadline.Text = err > 0
                ? T($"{err} issue(s) and {warn} warning(s) found", $"{err} erreur(s) et {warn} avertissement(s) détectés", $"تم رصد {err} خطأ و {warn} تنبيه")
                : T($"Running with {warn} minor warning(s)", $"Fonctionnel avec {warn} avertissement(s)", $"كل شيء يعمل مع {warn} تنبيه بسيط");
            LblSubline.Text = T(
                $"{ok} of {results.Count} healthy — click any row to view details or repair.",
                $"{ok} sur {results.Count} OK — cliquez sur une ligne pour voir les détails ou réparer.",
                $"{ok} سليم من أصل {results.Count} — اضغط على أي صف لعرض التفاصيل أو الإصلاح المباشر.");
        }

        if (fixableCount > 0)
        {
            BtnFixAll.Visibility = Visibility.Visible;
            BtnFixAll.Content = T($"Fix ({fixableCount})", $"Réparer ({fixableCount})", $"إصلاح ({fixableCount})");
            BtnScan.Style = (Style)FindResource("SubtleBtn");
        }
        else
        {
            BtnFixAll.Visibility = Visibility.Collapsed;
            BtnScan.Style = (Style)FindResource("PrimaryPillBtn");
        }

        for (int i = 0; i < results.Count; i++)
            RowsPanel.Children.Add(BuildCheckRow(results[i], isLast: i == results.Count - 1));
    }

    private Border BuildCheckRow(CheckResult res, bool isLast)
    {
        var dotHex = res.Status switch
        {
            CheckStatus.Ok => "#34D399",
            CheckStatus.Warn => "#FBBF24",
            _ => "#F87171"
        };
        var dotBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dotHex));
        bool isExpanded = _expandedIds.Contains(res.Id) || res.Status != CheckStatus.Ok;

        var wrapper = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22252E")),
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 12, 18, 12),
            Cursor = Cursors.Hand
        };

        var stack = new StackPanel();

        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = dotBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        Grid.SetColumn(dot, 0);
        rowGrid.Children.Add(dot);

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(new TextBlock
        {
            Text = res.GetTitle(_lang),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#F3F4F6"))
        });
        textCol.Children.Add(new TextBlock
        {
            Text = res.GetSummary(_lang),
            FontSize = 11.5,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E94A0")),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        });
        Grid.SetColumn(textCol, 1);
        rowGrid.Children.Add(textCol);

        var rightPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (res.Fixable && res.Status != CheckStatus.Ok)
        {
            var fixBtn = new Button
            {
                Content = res.GetFixLabel(_lang),
                Style = (Style)FindResource("SubtleBtn"),
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                Margin = new Thickness(8, 0, 8, 0)
            };
            fixBtn.Click += async (_, e) =>
            {
                e.Handled = true;
                await RunSingleFixAsync(res.Id);
            };
            rightPanel.Children.Add(fixBtn);
        }

        var chevron = new TextBlock
        {
            Text = isExpanded ? "\uE70E" : "\uE70D",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 9,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#6B7280")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        rightPanel.Children.Add(chevron);
        Grid.SetColumn(rightPanel, 2);
        rowGrid.Children.Add(rightPanel);

        stack.Children.Add(rowGrid);

        Border? detailsBox = null;
        if (!string.IsNullOrWhiteSpace(res.Details))
        {
            detailsBox = new Border
            {
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#121419")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#22252E")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(11, 7, 11, 7),
                Margin = new Thickness(20, 9, 0, 2),
                FlowDirection = FlowDirection.LeftToRight,
                Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = res.Details,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 11,
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E94A0")),
                    TextWrapping = TextWrapping.Wrap
                }
            };
            stack.Children.Add(detailsBox);
        }

        wrapper.MouseEnter += (_, _) => wrapper.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1C1F26"));
        wrapper.MouseLeave += (_, _) => wrapper.Background = Brushes.Transparent;
        wrapper.MouseLeftButtonUp += (_, _) =>
        {
            if (detailsBox == null) return;
            bool nowOpen = detailsBox.Visibility != Visibility.Visible;
            detailsBox.Visibility = nowOpen ? Visibility.Visible : Visibility.Collapsed;
            chevron.Text = nowOpen ? "\uE70E" : "\uE70D";
            if (nowOpen) _expandedIds.Add(res.Id);
            else _expandedIds.Remove(res.Id);
        };

        wrapper.Child = stack;
        return wrapper;
    }

    private async Task RunSingleFixAsync(string checkId)
    {
        if (_isBusy) return;
        SetBusy(true, T("Applying repair...", "Réparation en cours...", "جاري الإصلاح..."));
        AppendLog($"Fixing '{checkId}'...");

        FixOutcome? outcome = null;
        try
        {
            outcome = await Task.Run(() => _doctor.FixIssueAsync(checkId));
            AppendLog($"{outcome.CheckId}: {outcome.Message}");
        }
        catch (Exception ex)
        {
            AppendLog($"Fix error ({checkId}): {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }

        if (outcome is { Success: false })
        {
            MessageBox.Show(DoctorEngine.Anonymize(outcome.Message), "RL Career Doctor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RunScanAsync();
    }

    private async void BtnFixAll_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var fixable = _doctor.Results.Where(r => r.Fixable && r.Status != CheckStatus.Ok).ToList();
        if (fixable.Count == 0) return;

        var confirm = MessageBox.Show(
            T(
                $"Repair {fixable.Count} issue(s) with automatic backups & rollback first?",
                $"Réparer {fixable.Count} problème(s) avec sauvegarde et restauration automatique en cas d'erreur ?",
                $"سيتم إصلاح {fixable.Count} مشكلة مع حفظ نسخة احتياطية واسترجاع تلقائي عند أي خطأ.\nهل تريد المتابعة؟"),
            "RL Career Doctor",
            MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true, T("Applying fixes...", "Application des réparations...", "جاري تطبيق الإصلاحات..."));
        var failures = new List<string>();
        try
        {
            foreach (var item in fixable)
            {
                var outcome = await Task.Run(() => _doctor.FixIssueAsync(item.Id));
                AppendLog($"{outcome.CheckId}: {outcome.Message}");
                if (!outcome.Success) failures.Add($"{item.Id}: {outcome.Message}");
            }
        }
        catch (Exception ex)
        {
            failures.Add(ex.Message);
            AppendLog($"Batch fix error: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }

        if (failures.Count > 0)
        {
            MessageBox.Show(
                DoctorEngine.Anonymize(string.Join("\n\n", failures)),
                T("Some repairs did not complete", "Certaines réparations ont échoué", "تعذر إكمال بعض الإصلاحات"),
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        await RunScanAsync();
    }

    private async void BtnBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true, T("Creating backup...", "Création de la sauvegarde...", "جاري حفظ نسخة احتياطية..."));
        (bool ok, string msg) result = (false, "Backup failed.");
        try
        {
            result = await Task.Run(() => _doctor.BackupCareerSaves());
            AppendLog(result.msg);
        }
        catch (Exception ex)
        {
            result = (false, ex.Message);
            AppendLog($"Backup error: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
            if (_doctor.Results.Count > 0) RenderResults(_doctor.Results);
        }

        MessageBox.Show(result.msg, T("Backup", "Sauvegarde", "النسخ الاحتياطي"),
            MessageBoxButton.OK, result.ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnOpenBackups_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_doctor.Paths.BackupRoot);
            Process.Start(new ProcessStartInfo("explorer.exe", _doctor.Paths.BackupRoot) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"Could not open backups folder: {ex.Message}");
        }
    }

    private void BtnCopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_doctor.FormatDiscordReport());
            AppendLog(T(
                "Anonymized Discord report copied to clipboard.",
                "Rapport Discord anonymisé copié dans le presse-papiers.",
                "تم نسخ تقرير ديسكورد بنجاح (مع إخفاء البيانات الحساسة)"));
        }
        catch (Exception ex)
        {
            AppendLog($"Clipboard error: {ex.Message}");
        }
    }
}
