using System;

namespace SharpMSSQL.Modules
{
    /// <summary>
    /// 任意 SQL 查詢 (無 -M 時搭配 --sql 用)。
    /// 走 session 的 WrapRead,自動被 chain 包裝成 OPENQUERY。
    /// 結果透過 Sink 輸出。
    /// </summary>
    public static class RawSqlModule
    {
        public static void Run(SqlSession s, string sql)
        {
            if (string.IsNullOrWhiteSpace(sql)) return;

            s.Sink.Info("");
            s.Sink.Info("---- SQL ----");
            string wrapped = s.WrapRead(sql);
            s.Sink.Info(wrapped);
            s.Sink.Info("---- Result ----");

            try
            {
                s.ReadChainedToSink(sql);
            }
            catch (Exception e)
            {
                s.Sink.Error("Execute failed: " + e.Message);
            }
        }
    }
}
