using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SharpMSSQL
{
    /// <summary>
    /// 輸出接收器 — 每個 module 把「結果列」和「訊息」丟給 Sink,
    /// 由 Sink 決定要怎麼呈現 (stdout / CSV / sqldump / 組合)。
    /// </summary>
    public interface IOutputSink
    {
        /// <summary>先給欄位名稱。可選 — 有些 module 沒有表格資料</summary>
        void BeginResult(string[] columns);

        /// <summary>給一列資料</summary>
        void WriteRow(object[] row);

        /// <summary>結果列結束</summary>
        void EndResult();

        /// <summary>一般訊息 (log / 進度)</summary>
        void Info(string msg);

        /// <summary>錯誤訊息</summary>
        void Error(string msg);

        void Close();
    }

    // ---------- Stdout Sink ----------

    public class StdoutSink : IOutputSink
    {
        string[] _cols;

        public void BeginResult(string[] columns)
        {
            _cols = columns;
            if (columns == null || columns.Length == 0) return;
            string header = string.Join(" | ", columns);
            Console.WriteLine(header);
            Console.WriteLine(new string('-', Math.Min(80, header.Length)));
        }

        public void WriteRow(object[] row)
        {
            var vals = new string[row.Length];
            for (int i = 0; i < row.Length; i++)
                vals[i] = row[i] == null || row[i] == DBNull.Value ? "" : row[i].ToString();
            Console.WriteLine(string.Join(" | ", vals));
        }

        public void EndResult() { }

        public void Info(string msg) { Console.WriteLine(msg); }
        public void Error(string msg) { Console.Error.WriteLine(msg); }
        public void Close() { }
    }

    // ---------- Quiet Stdout Sink (-q / --quiet) ----------
    // Only prints data rows — no column headers, no info/progress lines.
    // Multi-column rows become TAB-separated so you can pipe to grep/awk.
    // Single-column rows become the plain value (what `-M loaddll --exec`
    // would print: just the command's stdout).

    public class QuietStdoutSink : IOutputSink
    {
        int _cols;

        public void BeginResult(string[] columns)
        {
            _cols = columns == null ? 0 : columns.Length;
            // No header printed in quiet mode.
        }

        public void WriteRow(object[] row)
        {
            if (row == null || row.Length == 0) return;
            if (row.Length == 1)
            {
                // Single-column row — just the raw value, trimmed of
                // trailing \r\n from cmdExec so we don't double-space.
                string v = (row[0] == null || row[0] == DBNull.Value) ? "" : row[0].ToString();
                Console.Write(v);
                if (!v.EndsWith("\n")) Console.WriteLine();
                return;
            }
            var vals = new string[row.Length];
            for (int i = 0; i < row.Length; i++)
                vals[i] = (row[i] == null || row[i] == DBNull.Value) ? "" : row[i].ToString();
            Console.WriteLine(string.Join("\t", vals));
        }

        public void EndResult() { }
        public void Info(string msg) { /* suppressed in quiet mode */ }
        public void Error(string msg) { Console.Error.WriteLine(msg); }
        public void Close() { }
    }

    // ---------- CSV Sink ----------

    public class CsvSink : IOutputSink
    {
        StreamWriter _w;
        string _path;

        public CsvSink(string path)
        {
            _path = path;
            _w = new StreamWriter(path, false, new UTF8Encoding(true));
        }

        public void BeginResult(string[] columns)
        {
            if (columns == null) return;
            _w.WriteLine(string.Join(",", EscapeAll(columns)));
        }

        public void WriteRow(object[] row)
        {
            var vals = new string[row.Length];
            for (int i = 0; i < row.Length; i++)
                vals[i] = row[i] == null || row[i] == DBNull.Value ? "" : row[i].ToString();
            _w.WriteLine(string.Join(",", EscapeAll(vals)));
        }

        public void EndResult()
        {
            _w.WriteLine();
            _w.Flush();
        }

        public void Info(string msg) { /* CSV 不嵌入 info */ }
        public void Error(string msg) { Console.Error.WriteLine("[csv] " + msg); }

        public void Close()
        {
            if (_w != null) { _w.Dispose(); _w = null; }
        }

        static string[] EscapeAll(string[] vals)
        {
            var res = new string[vals.Length];
            for (int i = 0; i < vals.Length; i++)
            {
                string v = vals[i] ?? "";
                if (v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0)
                    v = "\"" + v.Replace("\"", "\"\"") + "\"";
                res[i] = v;
            }
            return res;
        }
    }

    // ---------- SQL Dump Sink (產 INSERT) ----------

    public class SqlDumpSink : IOutputSink
    {
        StreamWriter _w;
        string _path;
        string[] _cols;
        string _tableName = "result";
        bool _headerWritten;

        public SqlDumpSink(string path)
        {
            _path = path;
            _w = new StreamWriter(path, false, new UTF8Encoding(false));
            _w.WriteLine("-- SharpMSSQL dump — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }

        public void BeginResult(string[] columns)
        {
            _cols = columns;
            _headerWritten = false;
            if (columns == null) return;
            var colsDef = new List<string>();
            foreach (var c in columns) colsDef.Add("[" + c + "] NVARCHAR(MAX)");
            _w.WriteLine("-- CREATE TABLE [" + _tableName + "] (" + string.Join(", ", colsDef) + ");");
            _headerWritten = true;
        }

        public void WriteRow(object[] row)
        {
            if (!_headerWritten) return;
            var vals = new List<string>();
            foreach (var v in row)
            {
                if (v == null || v == DBNull.Value) { vals.Add("NULL"); }
                else { vals.Add("N'" + v.ToString().Replace("'", "''") + "'"); }
            }
            _w.WriteLine("INSERT INTO [" + _tableName + "] VALUES (" + string.Join(", ", vals) + ");");
        }

        public void EndResult()
        {
            _w.WriteLine();
            _w.Flush();
        }

        public void Info(string msg) { _w.WriteLine("-- " + msg); }
        public void Error(string msg) { _w.WriteLine("-- ERROR: " + msg); Console.Error.WriteLine("[sqldump] " + msg); }

        public void Close()
        {
            if (_w != null) { _w.Dispose(); _w = null; }
        }
    }

    // ---------- Tee Sink (同時寫多個) ----------

    public class TeeSink : IOutputSink
    {
        readonly List<IOutputSink> _sinks;

        public TeeSink(params IOutputSink[] sinks) { _sinks = new List<IOutputSink>(sinks); }

        public void BeginResult(string[] c) { foreach (var s in _sinks) s.BeginResult(c); }
        public void WriteRow(object[] r) { foreach (var s in _sinks) s.WriteRow(r); }
        public void EndResult() { foreach (var s in _sinks) s.EndResult(); }
        public void Info(string m) { foreach (var s in _sinks) s.Info(m); }
        public void Error(string m) { foreach (var s in _sinks) s.Error(m); }
        public void Close() { foreach (var s in _sinks) s.Close(); }
    }

    // ---------- Null Sink (--no-stdout 時配 file-only) ----------

    public class NullSink : IOutputSink
    {
        public void BeginResult(string[] c) { }
        public void WriteRow(object[] r) { }
        public void EndResult() { }
        public void Info(string m) { }
        public void Error(string m) { Console.Error.WriteLine(m); /* 錯誤還是要讓人看到 */ }
        public void Close() { }
    }

    // ---------- 工廠 ----------

    public static class SinkFactory
    {
        public static IOutputSink Build(Options opt)
        {
            var sinks = new List<IOutputSink>();

            // 預設 stdout,除非 --no-stdout
            // -q / --quiet 換成只印 data rows 的 QuietStdoutSink
            if (!opt.NoStdout)
            {
                sinks.Add(opt.Quiet ? (IOutputSink)new QuietStdoutSink() : new StdoutSink());
            }

            if (!string.IsNullOrEmpty(opt.OutputFormat))
            {
                if (string.IsNullOrEmpty(opt.OutputFile))
                    throw new ArgumentException("--output requires --output-file <path>");

                switch (opt.OutputFormat.ToLowerInvariant())
                {
                    case "csv":
                        sinks.Add(new CsvSink(opt.OutputFile));
                        break;
                    case "sqldump":
                    case "sql":
                        sinks.Add(new SqlDumpSink(opt.OutputFile));
                        break;
                    default:
                        throw new ArgumentException("Unsupported --output format: " + opt.OutputFormat);
                }
            }

            if (sinks.Count == 0) return new NullSink();
            if (sinks.Count == 1) return sinks[0];
            return new TeeSink(sinks.ToArray());
        }
    }
}
