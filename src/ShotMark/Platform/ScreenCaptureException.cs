using System;

namespace ShotMark.Platform
{
    /// <summary>
    /// The system did not hand over the picture of the screen; the message tells the user what to do. When the
    /// user is the one who said no (the permission dialog of the portal), it is an <see cref="OperationCanceledException"/>.
    /// </summary>
    public sealed class ScreenCaptureException : Exception
    {
        public ScreenCaptureException(string message, Exception? inner = null) : base(message, inner)
        {
        }
    }
}
