namespace WebUIInfinite.Shared.Dto.Response
{
    /// <summary>[2026-12-17 operator player list] One online player for the operator's Players page.</summary>
    public class OperatorPlayerRow
    {
        public uint PilotId { get; set; }
        public string Name { get; set; } = "";
        /// <summary>battle, room (custom room), searching, idle.</summary>
        public string State { get; set; } = "idle";
        public string Mode { get; set; } = "";
        public string Region { get; set; } = "";
        public uint Level { get; set; }
        public uint ClassId { get; set; }
        public uint Grade { get; set; }
        public string ClientVersion { get; set; } = "";
        public string GameVersion { get; set; } = "";
        /// <summary>Short hook build key ("" when unknown).</summary>
        public string Hook { get; set; } = "";
        public string Connection { get; set; } = "";
        public string Activity { get; set; } = "";
        public int OnlineMinutes { get; set; }
        /// <summary>Only for operators allowed to see player IPs; otherwise empty.</summary>
        public string Ip { get; set; } = "";
        /// <summary>[master host player list] Federation id of the server the player is on ("" for this server).</summary>
        public string ServerId { get; set; } = "";
        /// <summary>[master host player list] Name of the server the player is on.</summary>
        public string ServerName { get; set; } = "";
        /// <summary>[master host player list] True when the player is on another federated server.</summary>
        public bool Remote { get; set; }
        /// <summary>[2026-12-20 VPN tag] The player's Client said their game traffic goes through a VPN.</summary>
        public bool Vpn { get; set; }
        /// <summary>[2026-12-20 standing player list tags] false = the player's PC has no working IPv6; null = has it or not known.</summary>
        public bool? Ipv6 { get; set; }
        /// <summary>[2026-12-20 standing player list tags] "closed" or "changed" router port; null = open or not known.</summary>
        public string? PortStatus { get; set; }
    }

    /// <summary>[master host player list] One server in the all-servers Players page.</summary>
    public class OperatorServerStatus
    {
        public string Name { get; set; } = "";
        public bool Ok { get; set; }
        public bool Local { get; set; }
        public int Players { get; set; }
        public string? Error { get; set; }
    }

    public class OperatorPlayersResponse
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public int Online { get; set; }
        public int Searching { get; set; }
        public int InMatch { get; set; }
        public int Idle { get; set; }
        public int Total { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public string Updated { get; set; } = "";
        public bool CanManage { get; set; }
        public bool CanModerate { get; set; }
        public bool SeesIps { get; set; }
        /// <summary>[master host player list] True when this page lists the players of every federated server.</summary>
        public bool AllServers { get; set; }
        public List<OperatorServerStatus> Servers { get; set; } = new();
        public List<OperatorPlayerRow> Players { get; set; } = new();
    }

    public class OperatorPlayerDetail
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public OperatorPlayerRow? Player { get; set; }
        /// <summary>Active bans and timeouts for this card (from the moderation list).</summary>
        public List<ModerationRowDto> Bans { get; set; } = new();
    }

    public class OperatorAuditRow
    {
        public string When { get; set; } = "";
        public string Who { get; set; } = "";
        public string Action { get; set; } = "";
        public string Target { get; set; } = "";
        public string Detail { get; set; } = "";
    }

    public class OperatorAuditResponse
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public List<OperatorAuditRow> Entries { get; set; } = new();
    }
}
