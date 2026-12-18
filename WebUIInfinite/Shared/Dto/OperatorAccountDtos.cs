namespace WebUIInfinite.Shared.Dto.Request
{
    /// <summary>[2026-12-17 server accounts] First-time setup: create the admin account. Proof: the setup code from the
    /// server console, or (upgraded servers only) the old operator password.</summary>
    public class OperatorFirstAdminRequest
    {
        public string SetupCode { get; set; } = "";
        public string LegacyPassword { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
    }

    public class OperatorAccountCreateRequest
    {
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        /// <summary>"admin" or "operator".</summary>
        public string Role { get; set; } = "operator";
        public List<string> Permissions { get; set; } = new();
    }

    /// <summary>Only the fields that are set change.</summary>
    public class OperatorAccountUpdateRequest
    {
        public string? Role { get; set; }
        public List<string>? Permissions { get; set; }
        public bool? Disabled { get; set; }
    }

    public class OperatorAccountPasswordRequest
    {
        /// <summary>Needed when changing your own password.</summary>
        public string CurrentPassword { get; set; } = "";
        public string Password { get; set; } = "";
    }
}

namespace WebUIInfinite.Shared.Dto.Response
{
    public class OperatorAccountRow
    {
        public string Id { get; set; } = "";
        public string Username { get; set; } = "";
        public string Role { get; set; } = "operator";
        public List<string> Permissions { get; set; } = new();
        public bool Disabled { get; set; }
        public string Created { get; set; } = "";
        public string LastSignIn { get; set; } = "";
        public bool IsYou { get; set; }
    }

    public class OperatorAccountsResponse
    {
        public bool Success { get; set; }
        public string Status { get; set; } = "";
        public string? Message { get; set; }
        public List<OperatorAccountRow> Accounts { get; set; } = new();
        /// <summary>Every permission an admin can give, in display order.</summary>
        public List<string> AllPermissions { get; set; } = new();
        /// <summary>A new session after changing your own password (the old one ended).</summary>
        public string? Session { get; set; }
    }
}
