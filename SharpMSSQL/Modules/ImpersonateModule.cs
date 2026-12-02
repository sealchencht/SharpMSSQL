using System;
using System.Collections.Generic;

namespace SharpMSSQL.Modules
{
    /// <summary>
    /// 17.2.1 — 列出可 IMPERSONATE 的 login (獨立操作)。
    ///
    /// 走 chain 時列 chain 最深那台的結果 (OPENQUERY)。
    ///
    /// 實際 impersonate 已搬到 Options.Impersonate → SqlSession.Impersonate()
    /// 當作管線修飾符,不再是獨立 module。
    ///
    /// 傳回列到的 login 清單,給 Program.Dispatch 判斷是否自動 impersonate 用。
    /// </summary>
    public static class ImpersonateModule
    {
        const string EnumQuery =
            "SELECT distinct b.name AS login_name FROM sys.server_permissions a " +
            "INNER JOIN sys.server_principals b ON a.grantor_principal_id = b.principal_id " +
            "WHERE a.permission_name = 'IMPERSONATE'";

        public static List<string> Enumerate(SqlSession s)
        {
            var found = new List<string>();
            try
            {
                var rows = s.ReadChained(EnumQuery);
                if (rows.Count == 0)
                {
                    s.Sink.Info("(No logins available to impersonate)");
                    return found;
                }

                s.Sink.BeginResult(new[] { "login_name" });
                foreach (var row in rows)
                {
                    string name = row != null && row.Length > 0 ? row[0] as string : null;
                    s.Sink.Info("Logins that can be impersonated: " + name);
                    s.Sink.WriteRow(row);
                    if (!string.IsNullOrEmpty(name)) found.Add(name);
                }
                s.Sink.EndResult();
            }
            catch (Exception e)
            {
                s.Sink.Error("Query failed: " + e.Message);
            }
            return found;
        }

        /// <summary>
        /// 從列到的 login 挑最適合自動 impersonate 的那個 (sa 優先,其次第一個)。
        /// </summary>
        public static string PickBest(List<string> logins)
        {
            if (logins == null || logins.Count == 0) return null;
            foreach (var l in logins)
                if (string.Equals(l, "sa", StringComparison.OrdinalIgnoreCase)) return l;
            return logins[0];
        }
    }
}
