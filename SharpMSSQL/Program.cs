using System;
using System.IO;
using SharpMSSQL.Modules;

namespace SharpMSSQL
{
    /// <summary>
    /// 管線:
    ///   1. Open connection           (SqlSession.Open)
    ///   2. Credential (impersonate)  session.Impersonate(opt.Impersonate)
    ///   3. Chain                     session.SetChain(opt.ChainHops)
    ///   4. OutputSink                SinkFactory.Build(opt) → session.Sink
    ///   5. Operation Dispatch        -M / --sql / 都沒有 → Identity
    ///   6. Sink.Close + Session.Dispose (REVERT + Close)
    /// </summary>
    internal class Program
    {
        static int Main(string[] args)
        {
            if (args == null || args.Length == 0)
            {
                Options.PrintShortHelp();
                return 0;
            }

            // --help / --help-full can appear anywhere now, not only at args[0].
            foreach (var a in args)
            {
                if (a == "-h" || a == "--help")      { Options.PrintShortHelp(); return 0; }
                if (a == "-hh" || a == "--help-full"){ Options.PrintHelp();      return 0; }
            }

            Options opt;
            try { opt = Options.Parse(args); }
            catch (Exception e)
            {
                Console.Error.WriteLine("Argument error: " + e.Message);
                Console.Error.WriteLine("Try: SharpMSSQL.exe --help");
                return 1;
            }

            // ---- Stage 1:連線 ----
            using (var s = SqlSession.Open(opt.Server, opt.Database,
                opt.User, opt.Password, opt.Quiet))
            {
                if (s == null) return 1;

                // ---- Stage 4:輸出 sink (提前建,因為後面所有 info/error 都走 sink) ----
                IOutputSink sink;
                try { sink = SinkFactory.Build(opt); }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Output configuration error: " + e.Message);
                    return 1;
                }
                s.Sink = sink;

                try
                {
                    // ---- Stage 2:Credential ----
                    if (!string.IsNullOrEmpty(opt.Impersonate))
                    {
                        s.Sink.Info("Before impersonation");
                        s.Sink.Info("Executing in the context of: " +
                                    s.ScalarLocal<string>("SELECT SYSTEM_USER;"));
                        try { s.Impersonate(opt.Impersonate); }
                        catch (Exception e)
                        {
                            s.Sink.Error("EXECUTE AS LOGIN failed: " + e.Message);
                            return 2;
                        }
                        s.Sink.Info("After impersonation");
                        s.Sink.Info("Executing in the context of: " +
                                    s.ScalarLocal<string>("SELECT SYSTEM_USER;"));
                        s.Sink.Info("");
                    }

                    // ---- Stage 3:Chain ----
                    s.SetChain(opt.ChainHops);

                    // ---- Stage 5:操作 dispatch ----
                    Dispatch(s, opt);
                }
                catch (Exception e)
                {
                    s.Sink.Error("Error: " + e.Message);
                    return 2;
                }
                finally
                {
                    sink.Close();
                }
            }

            // ---- Stage 6:Post-close finalization (--zip) ----
            // sink.Close() 已把輸出檔 flush 完,現在可以壓縮成 .zip 並刪原檔。
            MaybeZipOutput(opt);

            return 0;
        }

        static void MaybeZipOutput(Options opt)
        {
            if (!opt.Zip) return;
            if (string.IsNullOrEmpty(opt.OutputFile)) return;
            if (!File.Exists(opt.OutputFile))
            {
                Console.Error.WriteLine("[-] --zip skipped: output file not found: " + opt.OutputFile);
                return;
            }
            string zipPath = opt.OutputFile + ".zip";
            try
            {
                ZipHelper.ZipFile(opt.OutputFile, zipPath, opt.ZipPassword);
                File.Delete(opt.OutputFile);
                if (!opt.Quiet)
                {
                    string pwNote = string.IsNullOrEmpty(opt.ZipPassword)
                        ? "no password"
                        : "encrypted (PKZIP traditional)";
                    Console.WriteLine("[+] Zipped to: " + zipPath + "  (" + pwNote + ")");
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("[-] Zip failed: " + e.Message);
            }
        }

        static void Dispatch(SqlSession s, Options opt)
        {
            // 當 operation 什麼都沒指定 → 身份識別 (本機或 chain)
            if (string.IsNullOrEmpty(opt.Module) && string.IsNullOrEmpty(opt.Sql))
            {
                IdentityModule.Run(s);
                return;
            }

            // 有 --sql 但無 -M → raw SQL
            if (string.IsNullOrEmpty(opt.Module))
            {
                if (!s.HasImpersonation) IdentityModule.Run(s);
                RawSqlModule.Run(s, opt.Sql);
                return;
            }

            // -M 分派
            switch (opt.Module.ToLowerInvariant())
            {
                case "xp_dirtree":
                    XpDirtreeModule.Run(s, First(opt.ModuleArgs));
                    break;
                case "xp_cmdshell":
                    XpCmdShellModule.Run(s, First(opt.ModuleArgs));
                    break;
                case "sp_oacreate":
                    SpOACreateModule.Run(s, opt.Command);
                    break;
                case "loaddll":
                    LoadDllModule.Run(s, opt);
                    break;
                case "enum-impersonate":
                {
                    var logins = ImpersonateModule.Enumerate(s);
                    // If --sql follows, auto EXECUTE AS LOGIN using the enumerated
                    // login (sa preferred). Otherwise --sql would run under the
                    // original identity, which is not what the user expects.
                    bool hasFollowUp = !string.IsNullOrEmpty(opt.Sql);
                    if (hasFollowUp && !s.HasImpersonation && logins.Count > 0)
                    {
                        string pick = ImpersonateModule.PickBest(logins);
                        s.Sink.Info("");
                        s.Sink.Info("Auto-impersonating (for follow-up --sql): " + pick);
                        s.Sink.Info("Before impersonation");
                        s.Sink.Info("Executing in the context of: " +
                                    s.ScalarLocal<string>("SELECT SYSTEM_USER;"));
                        try { s.Impersonate(pick); }
                        catch (Exception e)
                        {
                            s.Sink.Error("EXECUTE AS LOGIN failed: " + e.Message);
                            break;
                        }
                        s.Sink.Info("After impersonation");
                        s.Sink.Info("Executing in the context of: " +
                                    s.ScalarLocal<string>("SELECT SYSTEM_USER;"));
                        s.Sink.Info("");
                    }
                    break;
                }
                case "enum-linkedserver":
                    LinkedServerModule.Enumerate(s, opt);
                    break;
                default:
                    s.Sink.Error("Unknown module: " + opt.Module);
                    s.Sink.Error("Available: xp_dirtree / xp_cmdshell / sp_OACreate / loaddll / impersonate / linkedserver");
                    break;
            }

            // -M 之後若還有 --sql,就在同身份 + 同 chain 下跑
            if (!string.IsNullOrEmpty(opt.Sql))
            {
                RawSqlModule.Run(s, opt.Sql);
            }
        }

        static string First(System.Collections.Generic.List<string> list)
        {
            return (list != null && list.Count > 0) ? list[0] : null;
        }
    }
}
