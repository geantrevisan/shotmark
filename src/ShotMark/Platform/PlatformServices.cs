namespace ShotMark.Platform
{
    /// <summary>The operating-system backend in use. The application installs the real one at startup (see <see cref="PlatformFactory"/>).</summary>
    public static class PlatformServices
    {
        private static IPlatform _current = new NullPlatform();

        public static IPlatform Current
        {
            get => _current;
            set => _current = value ?? new NullPlatform();
        }
    }
}
