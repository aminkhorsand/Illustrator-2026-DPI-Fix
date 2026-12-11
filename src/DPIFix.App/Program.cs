using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace DPIFix.App
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly NumericUpDown dpiInput;
        private readonly TextBox report;
        private string[] sourcePaths = Array.Empty<string>();

        public MainForm()
        {
            Text = "AI Export Fixer Pro";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(760, 520);
            MinimumSize = new Size(650, 420);
            Font = new Font("Segoe UI", 10);
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;

            var heading = new Label
            {
                Text = "AI Export Fixer Pro — اصلاح DPI خروجی Illustrator",
                AutoSize = true,
                Font = new Font("Segoe UI", 14, FontStyle.Bold),
                Margin = new Padding(0, 0, 0, 10)
            };

            var openButton = new Button { Text = "انتخاب تصویر(ها)", AutoSize = true, Padding = new Padding(6) };
            openButton.Click += (_, _) => SelectImages();

            var dpiLabel = new Label { Text = "DPI خروجی:", AutoSize = true, Anchor = AnchorStyles.None, Margin = new Padding(20, 8, 4, 0) };
            dpiInput = new NumericUpDown { Minimum = 1, Maximum = 2400, Value = 300, Width = 90, Margin = new Padding(0, 6, 0, 0) };

            var fixButton = new Button { Text = "اصلاح DPI و ذخیره", AutoSize = true, Padding = new Padding(6), Margin = new Padding(20, 3, 3, 3) };
            fixButton.Click += (_, _) => FixImages();

            var toolbar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
            toolbar.Controls.AddRange(new Control[] { openButton, dpiLabel, dpiInput, fixButton });

            report = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                BackColor = SystemColors.Window,
                Text = "یک یا چند فایل JPEG، PNG یا TIFF خروجی Illustrator را انتخاب کنید.\r\n\r\n" +
                       "فقط اطلاعات DPI داخل فایل عوض می‌شود؛ پیکسل‌ها، کیفیت و حجم فایل تغییر نمی‌کند.\r\n" +
                       "فایل اصلی دست نمی‌خورد و نسخه اصلاح‌شده کنار آن با پسوند _300dpi ذخیره می‌شود."
            };

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(heading, 0, 0);
            layout.Controls.Add(toolbar, 0, 1);
            layout.Controls.Add(report, 0, 2);
            Controls.Add(layout);
        }

        private void SelectImages()
        {
            using var dialog = new OpenFileDialog
            {
                Title = "انتخاب تصویر",
                Multiselect = true,
                Filter = "تصاویر (JPEG, PNG, TIFF)|*.jpg;*.jpeg;*.png;*.tif;*.tiff"
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;

            sourcePaths = dialog.FileNames;
            var sb = new StringBuilder();
            foreach (string path in sourcePaths)
            {
                sb.AppendLine("فایل: " + Path.GetFileName(path));
                try
                {
                    byte[] data = File.ReadAllBytes(path);
                    sb.AppendLine("  ابعاد پیکسلی: " + PixelSize(data));
                    sb.AppendLine("  حجم: " + FormatSize(data.Length));
                    AppendEntries(sb, DpiPatcher.Read(data));
                }
                catch (Exception ex)
                {
                    sb.AppendLine("  خطا در خواندن: " + ex.Message);
                }
                sb.AppendLine();
            }
            sb.AppendLine("برای ادامه، DPI را تنظیم و «اصلاح DPI و ذخیره» را بزنید.");
            report.Text = sb.ToString();
        }

        private void FixImages()
        {
            if (sourcePaths.Length == 0)
            {
                MessageBox.Show(this, "ابتدا یک تصویر انتخاب کنید.", "توجه",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1, MessageBoxOptions.RtlReading);
                return;
            }

            int dpi = (int)dpiInput.Value;
            var sb = new StringBuilder();
            int okCount = 0;

            foreach (string path in sourcePaths)
            {
                sb.AppendLine("فایل: " + Path.GetFileName(path));
                try
                {
                    string output = Path.Combine(
                        Path.GetDirectoryName(path)!,
                        Path.GetFileNameWithoutExtension(path) + "_" + dpi + "dpi" + Path.GetExtension(path));

                    if (File.Exists(output) &&
                        MessageBox.Show(this, "این فایل از قبل وجود دارد. جایگزین شود؟\n\n" + Path.GetFileName(output),
                            "جایگزینی فایل", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2, MessageBoxOptions.RtlReading) != DialogResult.Yes)
                    {
                        sb.AppendLine("  رد شد (فایل خروجی از قبل وجود داشت).");
                        sb.AppendLine();
                        continue;
                    }

                    byte[] original = File.ReadAllBytes(path);
                    var before = new List<DpiEntry>();
                    byte[] patched = DpiPatcher.SetDpi(original, dpi, before);
                    File.WriteAllBytes(output, patched);

                    // Verify by reading the saved file back from disk.
                    byte[] saved = File.ReadAllBytes(output);
                    List<DpiEntry> after = DpiPatcher.Read(saved);
                    bool dpiOk = after.Count > 0 && after.All(e =>
                        e.HasUnit && Math.Abs(e.X - dpi) < 0.5 && Math.Abs(e.Y - dpi) < 0.5);

                    string sizeBefore = PixelSize(original);
                    string sizeAfter = PixelSize(saved);
                    bool pixelsOk = sizeBefore == sizeAfter;
                    string windowsDpi = WindowsDpi(saved);

                    sb.AppendLine("  ذخیره شد: " + Path.GetFileName(output));
                    sb.AppendLine("  قبل:");
                    AppendEntries(sb, before);
                    sb.AppendLine("  بعد:");
                    AppendEntries(sb, after);
                    sb.AppendLine("  DPI از دید ویندوز: " + windowsDpi);
                    sb.AppendLine("  ابعاد پیکسلی: " + sizeAfter + (pixelsOk ? " (بدون تغییر)" : " — تغییر کرده!"));
                    sb.AppendLine("  حجم: " + FormatSize(original.Length) + " ← " + FormatSize(saved.Length));
                    sb.AppendLine("  اندازه چاپ: " + PrintSize(saved, dpi));
                    sb.AppendLine(dpiOk && pixelsOk ? "  ✔ بررسی موفق" : "  ✖ بررسی ناموفق — این فایل را تأییدشده ندانید.");
                    if (dpiOk && pixelsOk) okCount++;
                }
                catch (Exception ex)
                {
                    sb.AppendLine("  خطا: " + ex.Message);
                }
                sb.AppendLine();
            }

            report.Text = sb.ToString();
            bool allOk = okCount == sourcePaths.Length;
            MessageBox.Show(this,
                allOk
                    ? $"{okCount} فایل با {dpi} DPI ذخیره و بررسی شد.\n\nاکنون فایل خروجی را در سایت مقصد آزمایش کنید."
                    : $"{okCount} از {sourcePaths.Length} فایل موفق بود. جزئیات را در گزارش ببینید.",
                allOk ? "بررسی موفق" : "نیاز به بررسی",
                MessageBoxButtons.OK,
                allOk ? MessageBoxIcon.Information : MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button1,
                MessageBoxOptions.RtlReading);
        }

        private static void AppendEntries(StringBuilder sb, List<DpiEntry> entries)
        {
            if (entries.Count == 0)
            {
                sb.AppendLine("    هیچ اطلاعات DPI در فایل نیست (اکثر برنامه‌ها آن را 72 یا 96 فرض می‌کنند).");
                return;
            }
            foreach (var e in entries)
                sb.AppendLine("    " + e);
        }

        // Pixel dimensions and resolution as Windows (GDI+) reads them: an independent check.
        private static string PixelSize(byte[] data)
        {
            try
            {
                using var ms = new MemoryStream(data);
                using var img = Image.FromStream(ms, false, false);
                return $"{img.Width} × {img.Height}";
            }
            catch
            {
                return "نامشخص";
            }
        }

        private static string WindowsDpi(byte[] data)
        {
            try
            {
                using var ms = new MemoryStream(data);
                using var img = Image.FromStream(ms, false, false);
                return $"{img.HorizontalResolution:0.##} × {img.VerticalResolution:0.##}";
            }
            catch
            {
                return "نامشخص";
            }
        }

        private static string PrintSize(byte[] data, int dpi)
        {
            try
            {
                using var ms = new MemoryStream(data);
                using var img = Image.FromStream(ms, false, false);
                return $"{img.Width / (double)dpi * 2.54:0.##} × {img.Height / (double)dpi * 2.54:0.##} سانتی‌متر";
            }
            catch
            {
                return "نامشخص";
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:0.##} MB";
            return $"{bytes / 1024.0:0.#} KB";
        }
    }
}
