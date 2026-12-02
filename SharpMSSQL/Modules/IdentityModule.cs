using System;
using System.Collections.Generic;
using System.Data.SqlClient;

namespace SharpMSSQL.Modules
{
    /// <summary>
    /// 預設 (無 -M) 的身份識別。
    ///
    /// 無 chain:
    ///   Logged in as: &lt;login&gt;
    ///   Mapped to the user: &lt;dbuser&gt;
    ///   User is a member of public role
    ///   User is NOT a member of sysadmin role
    ///
    /// 有 chain:逐跳列出身份 (Listing 55 風格)
    ///   Executing as the login corp1\offsec on APPSRV01
    ///   Executing as the login sa on DC01
    /// </summary>
    public static class IdentityModule
    {
        public static void Run(SqlSession s)
        {
            if (s.HasChain)
            {
                PrintChain(s);
            }
            else
            {
                PrintLocal(s);
            }
        }

        static void PrintLocal(SqlSession s)
        {
            string login = s.ScalarLocal<string>("SELECT SYSTEM_USER;");
            string user = s.ScalarLocal<string>("SELECT USER_NAME();");

            s.Sink.Info("Logged in as: " + login);
            s.Sink.Info("Mapped to the user: " + user);
            CheckRole(s, "public");
            CheckRole(s, "sysadmin");
        }

        public static void PrintChain(SqlSession s)
        {
            string localSrv = s.ScalarLocal<string>("SELECT @@SERVERNAME;");
            string localLogin = s.ScalarLocal<string>("SELECT SYSTEM_USER;");
            s.Sink.Info("Executing as the login " + localLogin + " on " + localSrv);

            // 逐跳加,每層查 (@@SERVERNAME, SYSTEM_USER)
            for (int i = 1; i <= s.ChainHops.Count; i++)
            {
                var hopsSoFar = s.ChainHops.GetRange(0, i);
                string wrapped = Chain.WrapRead(hopsSoFar,
                    "SELECT @@SERVERNAME AS srv, SYSTEM_USER AS usr");
                try
                {
                    using (var cmd = new SqlCommand(wrapped, s.Con))
                    using (var r = cmd.ExecuteReader())
                    {
                        if (r.Read())
                        {
                            string srv = r["srv"] == null ? "?" : r["srv"].ToString();
                            string usr = r["usr"] == null ? "?" : r["usr"].ToString();
                            s.Sink.Info("Executing as the login " + usr + " on " + srv);
                        }
                    }
                }
                catch (Exception e)
                {
                    s.Sink.Error("Failed to get identity at hop " + i + " (" + s.ChainHops[i - 1] + "): " + e.Message);
                    return;
                }
            }
        }

        static void CheckRole(SqlSession s, string role)
        {
            int flag = s.ScalarLocal<int>("SELECT IS_SRVROLEMEMBER('" + role + "');");
            s.Sink.Info("User " + (flag == 1 ? "is a member of " : "is NOT a member of ") + role + " role");
        }
    }
}
