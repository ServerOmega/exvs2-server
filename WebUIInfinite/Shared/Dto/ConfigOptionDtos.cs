namespace WebUIInfinite.Shared.Dto.Request
{
    /// <summary>[2026-12-17 all options] One option change: a new value (as text), or back to the default.</summary>
    public class ConfigChange
    {
        public string Path { get; set; } = "";
        public string? Value { get; set; }
        public bool Reset { get; set; }
    }

    public class ConfigSaveRequest
    {
        public List<ConfigChange> Changes { get; set; } = new();
    }
}

namespace WebUIInfinite.Shared.Dto.Response
{
    public class ConfigOptionView
    {
        public string Path { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>toggle, integer, number, text, choice, list, unsupported.</summary>
        public string Kind { get; set; } = "";
        public string Description { get; set; } = "";
        public string Group { get; set; } = "";
        /// <summary>The value saved in server.json ("(set)" for a secret).</summary>
        public string Value { get; set; } = "";
        /// <summary>The value the running server uses (never filled for secrets).</summary>
        public string Running { get; set; } = "";
        public string Default { get; set; } = "";
        public bool IsDefault { get; set; }
        public bool Secret { get; set; }
        public bool IsSet { get; set; }
        public bool Locked { get; set; }
        public string? LockReason { get; set; }
        public bool Live { get; set; }
        public bool PendingRestart { get; set; }
        public bool CanEdit { get; set; }
        public List<string>? Choices { get; set; }
        public double? Min { get; set; }
        public double? Max { get; set; }
    }

    public class ConfigSectionView
    {
        public string Name { get; set; } = "";
        public List<ConfigOptionView> Options { get; set; } = new();
    }

    public class ConfigOptionsView
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public int RestartPending { get; set; }
        public bool CanRestart { get; set; }
        public List<ConfigSectionView> Sections { get; set; } = new();
    }

    public class ConfigSaveResponse
    {
        public bool Success { get; set; }
        public List<string> Messages { get; set; } = new();
        public List<string> Applied { get; set; } = new();
        public List<string> RestartNeeded { get; set; } = new();
        public string? Backup { get; set; }
    }
}
