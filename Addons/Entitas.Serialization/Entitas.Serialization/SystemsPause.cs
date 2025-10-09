namespace Entitas.Serialization {

    /// Simple helper to pause/resume Systems execution at a high level.
    /// This is a minimal backport and doesn't hook into Systems internals.
    public sealed class SystemsPause {
        bool _paused;
        public void Pause() { _paused = true; }
        public void Resume() { _paused = false; }
        public bool IsPaused { get { return _paused; } }
    }
}

