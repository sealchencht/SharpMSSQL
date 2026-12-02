using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Text;

namespace SharpMSSQL.Modules
{
    /// <summary>
    /// 17.3 — 列舉 linked server + 探測遠端權限。
    ///
    /// 給 OSEP 操作員一眼看出 pivot 點:
    ///   - sys.servers      本地視角的 rpc_out / data_access
    ///   - OPENQUERY probe  遠端拿到的身份 + server-role 成員 (地面真實)
    ///
    /// 不查 sys.linked_logins — 它常因欠 VIEW ANY DEFINITION 看不到,
    /// 而且 probe 成功時 mapping 的 config 細節無關緊要。
    ///
    /// 走 chain 時列 chain 最深那台的 linked server,再多嵌一層 OPENQUERY 探測。
    /// </summary>
    public static class LinkedServerModule
    {
        public static void Enumerate(SqlSession s, Options opt)
        {
            List<LinkedServerInfo> servers;
            try
            {
                servers = FetchServers(s);
            }
            catch (Exception e)
            {
                s.Sink.Error("Failed to enumerate linked servers: " + e.Message);
                return;
            }

            if (servers.Count == 0)
            {
                s.Sink.Info("No linked servers configured.");
                return;
            }

            foreach (var srv in servers)
            {
                try { ProbeRemote(s, srv); }
                catch (Exception e) { srv.RemoteError = ShortErr(e); }
            }

            EmitBlocks(s, servers, opt);

            if (opt.Quiet || !string.IsNullOrEmpty(opt.OutputFormat))
                EmitTabular(s, servers);
        }

        // -------- Model --------

        class LinkedServerInfo
        {
            public string Name;
            public string Product;
            public string Provider;
            public string DataSource;
            public bool IsRpcOut;
            public bool IsDataAccess;

            // 遠端 probe
            public string RemoteIdentity;
            public string RemoteMappedUser;
            public bool? IsSysadmin;
            public bool? IsServeradmin;
            public bool? IsSecurityadmin;
            public bool? IsDbcreator;
            public string RemoteServer;
            public string RemoteVersion;
            public string RemoteError;

            public string RoleFlags
            {
                get
                {
                    var parts = new List<string>();
                    if (IsSysadmin      == true) parts.Add("sysadmin");
                    if (IsServeradmin   == true) parts.Add("serveradmin");
                    if (IsSecurityadmin == true) parts.Add("securityadmin");
                    if (IsDbcreator     == true) parts.Add("dbcreator");
                    return parts.Count == 0 ? "" : string.Join(",", parts.ToArray());
                }
            }
        }

        // -------- SQL fetches --------

        static List<LinkedServerInfo> FetchServers(SqlSession s)
        {
            string inner =
                "SELECT name, product, provider, data_source, " +
                "is_rpc_out_enabled, is_data_access_enabled " +
                "FROM sys.servers WHERE is_linked = 1";
            string wrapped = Chain.WrapRead(s.ChainHops, inner);

            var list = new List<LinkedServerInfo>();
            using (var cmd = new SqlCommand(wrapped, s.Con))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    list.Add(new LinkedServerInfo
                    {
                        Name         = AsString(r["name"]),
                        Product      = AsString(r["product"]),
                        Provider     = AsString(r["provider"]),
                        DataSource   = AsString(r["data_source"]),
                        IsRpcOut     = Convert.ToBoolean(r["is_rpc_out_enabled"]),
                        IsDataAccess = Convert.ToBoolean(r["is_data_access_enabled"]),
                    });
                }
            }
            return list;
        }

        /// <summary>透過 OPENQUERY 到遠端拿 SYSTEM_USER + server-role 成員</summary>
        static void ProbeRemote(SqlSession s, LinkedServerInfo srv)
        {
            string probe =
                "SELECT " +
                "CAST(SYSTEM_USER AS NVARCHAR(256)) AS remote_login, " +
                "CAST(USER_NAME()  AS NVARCHAR(256)) AS mapped_user, " +
                "CAST(IS_SRVROLEMEMBER('sysadmin')      AS INT) AS is_sysadmin, " +
                "CAST(IS_SRVROLEMEMBER('serveradmin')   AS INT) AS is_serveradmin, " +
                "CAST(IS_SRVROLEMEMBER('securityadmin') AS INT) AS is_securityadmin, " +
                "CAST(IS_SRVROLEMEMBER('dbcreator')     AS INT) AS is_dbcreator, " +
                "CAST(@@SERVERNAME AS NVARCHAR(256)) AS remote_server, " +
                "CAST(LEFT(@@VERSION, 80) AS NVARCHAR(80)) AS remote_version";

            var hops = new List<string>(s.ChainHops);
            hops.Add(srv.Name);
            string wrapped = Chain.WrapRead(hops, probe);

            using (var cmd = new SqlCommand(wrapped, s.Con))
            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    srv.RemoteIdentity   = AsString(r["remote_login"]);
                    srv.RemoteMappedUser = AsString(r["mapped_user"]);
                    srv.IsSysadmin       = AsBool01(r["is_sysadmin"]);
                    srv.IsServeradmin    = AsBool01(r["is_serveradmin"]);
                    srv.IsSecurityadmin  = AsBool01(r["is_securityadmin"]);
                    srv.IsDbcreator      = AsBool01(r["is_dbcreator"]);
                    srv.RemoteServer     = AsString(r["remote_server"]);
                    srv.RemoteVersion    = SingleLine(AsString(r["remote_version"]));
                }
            }
        }

        // -------- helpers --------

        static string AsString(object o)
        {
            return (o == null || o == DBNull.Value) ? null : o.ToString();
        }

        static bool? AsBool01(object o)
        {
            if (o == null || o == DBNull.Value) return null;
            return Convert.ToInt32(o) == 1;
        }

        static string SingleLine(string v)
        {
            if (v == null) return null;
            return v.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        }

        static string ShortErr(Exception e)
        {
            string m = e.Message ?? "";
            int nl = m.IndexOf('\n');
            if (nl > 0) m = m.Substring(0, nl).Trim();
            if (m.Length > 200) m = m.Substring(0, 200) + "...";
            return m;
        }

        /// <summary>
        /// 組出可以直接 copy-paste 的 CLI 前綴 (auth + server + db + impersonate)。
        /// Chain 不帶 — 下一行會自己接 -L。
        /// </summary>
        static string BuildReplayPrefix(Options opt)
        {
            var sb = new StringBuilder("SharpMSSQL.exe ");
            if (!string.IsNullOrEmpty(opt.User) && !string.IsNullOrEmpty(opt.Password))
                sb.Append("-u ").Append(opt.User).Append(" -p ").Append(opt.Password).Append(' ');
            sb.Append(opt.Server).Append(' ').Append(opt.Database);
            if (!string.IsNullOrEmpty(opt.Impersonate))
                sb.Append(" --impersonate ").Append(opt.Impersonate);
            return sb.ToString();
        }

        /// <summary>
        /// Chain 參數:若使用者原本已有 chain (如 -L dc01),pivot 下一跳要疊上去
        /// (變成 -L dc01,APPSRV01),不是取代。
        /// </summary>
        static string BuildChainArg(Options opt, string nextHop)
        {
            if (opt.ChainHops != null && opt.ChainHops.Count > 0)
                return string.Join(",", opt.ChainHops.ToArray()) + "," + nextHop;
            return nextHop;
        }

        // -------- Emission --------

        static void EmitBlocks(SqlSession s, List<LinkedServerInfo> servers, Options opt)
        {
            foreach (var srv in servers)
            {
                s.Sink.Info("[*] Linked server: " + srv.Name);
                s.Sink.Info("    data_source          " + (srv.DataSource ?? "(?)"));

                if (srv.RemoteError != null)
                {
                    s.Sink.Info("    probe                FAILED");
                    s.Sink.Info("    error                " + srv.RemoteError);
                }
                else
                {
                    string pivotMark = srv.IsSysadmin == true ? "   <-- PIVOT TARGET (sysadmin)" : "";
                    s.Sink.Info("    remote_identity      " + (srv.RemoteIdentity ?? "?") + pivotMark);
                    s.Sink.Info("    remote_db_user       " + (srv.RemoteMappedUser ?? "?"));
                    string roles = srv.RoleFlags;
                    s.Sink.Info("    remote_server_roles  " + (string.IsNullOrEmpty(roles) ? "(public only)" : roles));
                }

                s.Sink.Info("    is_rpc_out_enabled   " + srv.IsRpcOut     + "   (EXEC...AT works)");
                s.Sink.Info("    is_data_access       " + srv.IsDataAccess + "   (OPENQUERY works)");
                s.Sink.Info("");
            }

            // --- summary: pivot candidates ---
            var pivots = new List<LinkedServerInfo>();
            foreach (var srv in servers)
                if (srv.IsSysadmin == true) pivots.Add(srv);

            if (pivots.Count > 0)
            {
                s.Sink.Info("[!] PIVOT CANDIDATES - remote sysadmin reachable via:");
                foreach (var p in pivots)
                    s.Sink.Info("    - " + p.Name + " (as " + (p.RemoteIdentity ?? "?") + ")");

                string prefix = BuildReplayPrefix(opt);
                string chain = BuildChainArg(opt, pivots[0].Name);
                s.Sink.Info("");
                s.Sink.Info("    Suggested next:");
                s.Sink.Info("    " + prefix + " -L " + chain + " --sql \"SELECT SYSTEM_USER\"");
                s.Sink.Info("    " + prefix + " -L " + chain + " -M xp_cmdshell \"whoami\"");
            }
        }

        static void EmitTabular(SqlSession s, List<LinkedServerInfo> servers)
        {
            s.Sink.BeginResult(new[] {
                "name", "data_source",
                "rpc_out", "data_access",
                "remote_identity", "remote_db_user", "remote_server_roles",
                "remote_server", "remote_version", "probe_status"
            });
            foreach (var srv in servers)
            {
                s.Sink.WriteRow(new object[] {
                    srv.Name,
                    srv.DataSource,
                    srv.IsRpcOut,
                    srv.IsDataAccess,
                    srv.RemoteIdentity,
                    srv.RemoteMappedUser,
                    srv.RoleFlags,
                    srv.RemoteServer,
                    srv.RemoteVersion,
                    srv.RemoteError == null ? "OK" : "FAILED: " + srv.RemoteError
                });
            }
            s.Sink.EndResult();
        }
    }
}
