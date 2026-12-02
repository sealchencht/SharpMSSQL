using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;

namespace SharpMSSQL
{
    /// <summary>
    /// SqlConnection 的管線包裝。
    ///
    /// 建立順序 (由 Program.Main 控制):
    ///   1. Open               — Kerberos 無密碼連線
    ///   2. Impersonate        — 選用 EXECUTE AS LOGIN
    ///   3. SetChain           — 選用 linked server 鏈
    ///   4. (operation uses)   — WrapRead / WrapExec 自動包裝任何 SQL
    ///   5. Dispose            — 自動 REVERT (若有 impersonate 過) + Close
    ///
    /// 所有操作共用的 helpers:
    ///   ReadInto / ExecChained / ScalarLocal
    /// </summary>
    public class SqlSession : IDisposable
    {
        public SqlConnection Con { get; private set; }
        public string Server { get; private set; }
        public string Database { get; private set; }
        public string ImpersonatedAs { get; private set; }     // 目前 impersonate 的身份
        public List<string> ChainHops { get; private set; }    // 當前 chain

        public IOutputSink Sink { get; set; }                  // 結果輸出目標

        public bool HasChain { get { return ChainHops != null && ChainHops.Count > 0; } }
        public bool HasImpersonation { get { return !string.IsNullOrEmpty(ImpersonatedAs); } }

        public static SqlSession Open(string server, string database,
            string user = null, string password = null, bool quiet = false)
        {
            // SQL Auth when both user and password are given; otherwise
            // Integrated Security (Kerberos / NTLM using current Windows user).
            var b = new System.Data.SqlClient.SqlConnectionStringBuilder
            {
                DataSource = server,
                InitialCatalog = database,
            };
            if (!string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(password))
            {
                b.IntegratedSecurity = false;
                b.UserID = user;
                b.Password = password;
            }
            else
            {
                b.IntegratedSecurity = true;
            }

            var con = new SqlConnection(b.ConnectionString);
            try { con.Open(); }
            catch (Exception e)
            {
                Console.Error.WriteLine("Auth failed: " + e.Message);
                return null;
            }
            if (!quiet)
            {
                string mode = b.IntegratedSecurity
                    ? "Integrated Security"
                    : "SQL Auth as [" + user + "]";
                Console.WriteLine("Auth success! (" + mode + ")");
            }

            return new SqlSession
            {
                Con = con,
                Server = server,
                Database = database,
                ChainHops = new List<string>()
            };
        }

        // ---------- Credential 層 ----------

        public void Impersonate(string login)
        {
            if (string.IsNullOrWhiteSpace(login))
                throw new ArgumentException("--impersonate login must not be empty");

            string escaped = login.Replace("'", "''");
            using (var cmd = new SqlCommand("EXECUTE AS LOGIN = '" + escaped + "';", Con))
                cmd.ExecuteNonQuery();
            ImpersonatedAs = login;
            if (Sink != null) Sink.Info("[credential] Impersonated as login: " + login);
        }

        public void Revert()
        {
            if (!HasImpersonation) return;
            try
            {
                using (var cmd = new SqlCommand("REVERT;", Con))
                    cmd.ExecuteNonQuery();
            }
            catch { }
            ImpersonatedAs = null;
        }

        // ---------- Chain 層 ----------

        public void SetChain(List<string> hops)
        {
            ChainHops = hops ?? new List<string>();
            if (Sink != null && HasChain)
                Sink.Info("[chain] Linked server chain: " + Chain.FormatHops(ChainHops));
        }

        /// <summary>包裝為 SELECT OPENQUERY 版 (若有 chain)。給 RawSqlModule 用</summary>
        public string WrapRead(string sql) { return Chain.WrapRead(ChainHops, sql); }

        /// <summary>包裝為 EXEC AT 版 (若有 chain)。給 xp_cmdshell / xp_dirtree / sp_OACreate / loaddll 用</summary>
        public string WrapExec(string sql) { return Chain.WrapExec(ChainHops, sql); }

        // ---------- 低階 SQL 執行 ----------

        /// <summary>本機 scalar (不走 chain,給 IdentityModule 查本機身份用)</summary>
        public T ScalarLocal<T>(string sql)
        {
            using (var cmd = new SqlCommand(sql, Con))
            using (var r = cmd.ExecuteReader())
            {
                if (r.Read())
                {
                    object v = r[0];
                    if (v == null || v == DBNull.Value) return default(T);
                    return (T)Convert.ChangeType(v, typeof(T));
                }
            }
            return default(T);
        }

        /// <summary>在當前 chain 下跑一條 SELECT 並讀所有列</summary>
        public List<object[]> ReadChained(string inner)
        {
            string wrapped = WrapRead(inner);
            var rows = new List<object[]>();
            using (var cmd = new SqlCommand(wrapped, Con))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var row = new object[r.FieldCount];
                    r.GetValues(row);
                    rows.Add(row);
                }
            }
            return rows;
        }

        /// <summary>在當前 chain 下跑 SELECT 並透過 Sink 輸出結果 (含欄位名)</summary>
        public void ReadChainedToSink(string inner)
        {
            string wrapped = WrapRead(inner);
            using (var cmd = new SqlCommand(wrapped, Con))
            using (var r = cmd.ExecuteReader())
            {
                var cols = new string[r.FieldCount];
                for (int i = 0; i < r.FieldCount; i++) cols[i] = r.GetName(i);
                Sink.BeginResult(cols);
                while (r.Read())
                {
                    var row = new object[r.FieldCount];
                    r.GetValues(row);
                    Sink.WriteRow(row);
                }
                Sink.EndResult();
            }
        }

        /// <summary>在當前 chain 下跑 non-SELECT (sproc / DDL),用 EXEC AT 包</summary>
        public int ExecChained(string inner)
        {
            string wrapped = WrapExec(inner);
            using (var cmd = new SqlCommand(wrapped, Con))
                return cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// 在當前 chain 下跑 sproc 並讀結果 (xp_cmdshell 的 stdout、sp_linkedservers 的 rows)。
        /// chain = 0 → 直接 ExecuteReader
        /// chain &gt; 0 → sproc 的結果不能透過單純 EXEC AT 取回,改用 OPENQUERY 讀一個 wrapper SELECT
        ///              不過 xp_cmdshell 走 EXEC AT 也能讀 stdout — ExecuteReader 會拿到結果列
        /// </summary>
        public void ExecReaderChainedToSink(string inner)
        {
            string wrapped = WrapExec(inner);
            using (var cmd = new SqlCommand(wrapped, Con))
            using (var r = cmd.ExecuteReader())
            {
                var cols = new string[r.FieldCount];
                for (int i = 0; i < r.FieldCount; i++) cols[i] = r.GetName(i);
                Sink.BeginResult(cols);
                while (r.Read())
                {
                    var row = new object[r.FieldCount];
                    r.GetValues(row);
                    Sink.WriteRow(row);
                }
                Sink.EndResult();
            }
        }

        public void Dispose()
        {
            Revert();
            if (Con != null)
            {
                try { Con.Close(); } catch { }
                Con.Dispose();
                Con = null;
            }
        }
    }
}
