using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// スクリーンショットの保存結果
    /// </summary>
    public sealed class ScreenshotResult
    {
        public bool Success { get; set; }
        public string FilePath { get; set; }
        public bool CopiedToClipboard { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// 取得した BGRA32 フレームを PNG ファイルとして自動保存し、同時にクリップボードへコピーするサービス
    /// </summary>
    public static class ScreenshotService
    {
        /// <summary>
        /// フレームを PNG 保存（PiP_yyyyMMdd_HHmmss_fff.png）し、クリップボードへ画像をコピーする。
        /// クリップボード操作を含むため UI (STA) スレッドから呼び出すこと。
        /// </summary>
        /// <param name="frame">保存対象の BGRA32 フレーム</param>
        /// <param name="targetDirectory">保存先フォルダ（省略時は AppSettings の設定値）</param>
        public static ScreenshotResult SaveAndCopy(CapturedFrame frame, string targetDirectory = null)
        {
            if (frame == null || frame.Buffer == null || frame.Width <= 0 || frame.Height <= 0)
            {
                return new ScreenshotResult
                {
                    Success = false,
                    ErrorMessage = LocalizationService.Get("ErrScreenshotNoFrame")
                };
            }

            try
            {
                string dir = string.IsNullOrWhiteSpace(targetDirectory)
                    ? AppSettings.Instance.GetEffectiveScreenshotDirectory()
                    : targetDirectory;

                Directory.CreateDirectory(dir);

                string fileName = "PiP_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png";
                string filePath = Path.Combine(dir, fileName);

                // PrintWindow 由来フレームはアルファ値が 0 になるケースがあるため、
                // PixelFormats.Bgr32 を使用して完全不透明な画像として生成・保存する
                var bitmap = BitmapSource.Create(
                    frame.Width,
                    frame.Height,
                    96,
                    96,
                    PixelFormats.Bgr32,
                    null,
                    frame.Buffer,
                    frame.Stride);
                bitmap.Freeze();

                // PNG ファイルとして書き出し
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    encoder.Save(fs);
                }

                // クリップボードへコピー（他アプリによる一時的なクリップボードロック対策でリトライ）
                bool copied = TryCopyToClipboard(bitmap);

                Logger.Instance.Info("スクリーンショットを保存しました: " + filePath
                    + " (" + frame.Width + "x" + frame.Height + ", clipboard=" + copied + ")");

                return new ScreenshotResult
                {
                    Success = true,
                    FilePath = filePath,
                    CopiedToClipboard = copied
                };
            }
            catch (Exception ex)
            {
                Logger.Instance.Error("スクリーンショットの保存に失敗しました: " + ex);
                return new ScreenshotResult
                {
                    Success = false,
                    ErrorMessage = ex.Message
                };
            }
        }

        /// <summary>
        /// クリップボードへ画像をコピーする（最大 5 回リトライ）
        /// </summary>
        private static bool TryCopyToClipboard(BitmapSource bitmap)
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    Clipboard.SetImage(bitmap);
                    return true;
                }
                catch (Exception)
                {
                    Thread.Sleep(30);
                }
            }
            Logger.Instance.Warn("クリップボードへの画像コピーに失敗しました（他アプリが使用中の可能性があります）。");
            return false;
        }
    }
}
