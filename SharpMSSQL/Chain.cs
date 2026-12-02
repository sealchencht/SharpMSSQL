using System.Collections.Generic;

namespace SharpMSSQL
{
    /// <summary>
    /// Linked Server Chain 的 SQL 包裝工具。
    ///
    /// 兩種模式:
    ///   WrapRead  — 用於 SELECT:OPENQUERY (每多包一層,所有 ' 雙倍)
    ///   WrapExec  — 用於 sproc / DDL:EXEC('...') AT linked_server
    ///
    /// 口訣:每跨一層,所有的 ' 都雙倍一次
    /// </summary>
    public static class Chain
    {
        /// <summary>
        /// 讀模式包裝 (SELECT via OPENQUERY)。
        /// hops = ["DC01"], inner = "SELECT @@SERVERNAME"
        ///   → SELECT * FROM OPENQUERY("DC01", 'SELECT @@SERVERNAME')
        ///
        /// hops = ["DC01","APPSRV01"]
        ///   → SELECT * FROM OPENQUERY("DC01",
        ///       'SELECT * FROM OPENQUERY("APPSRV01", ''SELECT @@SERVERNAME'')')
        /// </summary>
        public static string WrapRead(List<string> hops, string innerSql)
        {
            if (hops == null || hops.Count == 0) return innerSql;
            string cur = innerSql;
            for (int i = hops.Count - 1; i >= 0; i--)
            {
                string escaped = cur.Replace("'", "''");
                cur = string.Format(
                    "SELECT * FROM OPENQUERY(\"{0}\", '{1}')",
                    hops[i], escaped);
            }
            return cur;
        }

        /// <summary>
        /// 執行模式包裝 (stored proc / DDL via EXEC(...) AT)。
        /// 需要該 linked server 的 RPC Out = true。
        ///
        /// hops = ["DC01"], inner = "EXEC sp_configure 'xp_cmdshell', 1"
        ///   → EXEC('EXEC sp_configure ''xp_cmdshell'', 1') AT DC01
        ///
        /// hops = ["DC01","APPSRV01"]
        ///   → EXEC('EXEC(''EXEC sp_configure ''''xp_cmdshell'''', 1'') AT APPSRV01') AT DC01
        /// </summary>
        public static string WrapExec(List<string> hops, string innerSql)
        {
            if (hops == null || hops.Count == 0) return innerSql;
            string cur = innerSql;
            for (int i = hops.Count - 1; i >= 0; i--)
            {
                string escaped = cur.Replace("'", "''");
                cur = string.Format("EXEC('{0}') AT {1}", escaped, hops[i]);
            }
            return cur;
        }

        /// <summary>
        /// 解析 "dc01,appsrv01" 形式的 CSV 為 List
        /// </summary>
        public static List<string> ParseHops(string csv)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(csv)) return list;
            foreach (var h in csv.Split(','))
            {
                var t = h.Trim();
                if (t.Length > 0) list.Add(t);
            }
            return list;
        }

        public static string FormatHops(List<string> hops)
        {
            if (hops == null || hops.Count == 0) return "(local)";
            return string.Join(" → ", hops.ToArray());
        }
    }
}
