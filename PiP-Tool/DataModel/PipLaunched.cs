namespace PiP_Tool.DataModel
{
    /// <summary>
    /// Marker message sent after a PiP window has been opened (from the
    /// launcher row buttons, the full-screen selection overlay or the classic
    /// cropper). The launcher can react to it, e.g. minimize itself according
    /// to the "minimize launcher after PIP" setting
    /// </summary>
    public class PipLaunched
    {
    }
}