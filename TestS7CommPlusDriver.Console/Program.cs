using System;
using System.Collections.Generic;
using S7CommPlusDriver;

namespace TestS7CommPlusDriver.Console
{
    /// <summary>
    /// 西门子 S7 驱动控制台演示：连接 → 加载符号表 → 浏览抽样 → 读抽样 → 断开。
    /// 只读演示，不写 PLC；写用法见 Main 末尾注释。
    ///
    /// 用法:
    ///   TestS7CommPlusDriver.Console.exe &lt;host&gt; [port=102] [user] [password] [projectPath]
    /// 说明:
    ///   给 projectPath（博途工程 .ap* 或工程目录）则离线建树；否则在线从 PLC 加载。
    /// </summary>
    static class Program
    {
        static int Main(string[] args)
        {
            if (args.Length < 1)
            {
                System.Console.WriteLine("用法: TestS7CommPlusDriver.Console.exe <host> [port=102] [user] [password] [projectPath]");
                System.Console.WriteLine("示例: TestS7CommPlusDriver.Console.exe 192.168.0.1");
                System.Console.WriteLine("      TestS7CommPlusDriver.Console.exe 192.168.0.1 102 \"\" \"\" project.ap17");
                return 0;
            }
            string host = args[0];
            int port = args.Length > 1 ? int.Parse(args[1]) : 102;
            string user = args.Length > 2 ? args[2] : "";
            string password = args.Length > 3 ? args[3] : "";
            string projectPath = args.Length > 4 ? args[4] : null;

            var driver = new S7CommPlusConnection();
            try
            {
                // 1. 连接 PLC
                if (!driver.Connect(host, port, user, password))
                {
                    System.Console.WriteLine("连接失败: " + host + ":" + port);
                    return 1;
                }
                System.Console.WriteLine("已连接 " + host + ":" + port);

                // 2. 符号表：离线工程优先（返回 0 成功），否则在线加载
                bool loaded = projectPath != null
                    ? driver.LoadSymbolsFromFile(projectPath) == 0
                    : driver.LoadSymbolsFromPLC();
                if (!loaded)
                {
                    System.Console.WriteLine("符号表加载失败（详见驱动日志）。");
                    return 1;
                }
                System.Console.WriteLine(projectPath != null ? "离线符号表已加载: " + projectPath : "在线符号表已加载");

                // 3. 浏览顶层符号组
                List<SymbolNode> groups = driver.Browse(null);
                System.Console.WriteLine("顶层符号组: " + groups.Count + " 个");
                for (int i = 0; i < groups.Count && i < 5; i++)
                    System.Console.WriteLine("  " + groups[i].Name + "  (" + groups[i].Datatype + ")");

                // 4. 读抽样：取前 8 个可读原子叶节点
                List<SymbolNode> leaves = driver.LoadAllSymbolicInfo();
                var names = new List<string>();
                foreach (SymbolNode leaf in leaves)
                {
                    if (names.Count >= 8) break;
                    if (leaf.IsContainer) continue;
                    if (leaf.Access == AccessRight.None) continue;
                    if (leaf.Datatype == VarType.UNDEFINED || leaf.Datatype == VarType.STRUCT ||
                        leaf.Datatype == VarType.ARRAY || leaf.Datatype == VarType.ROOT) continue;
                    names.Add(leaf.SymbolPath);
                }
                if (names.Count == 0)
                {
                    System.Console.WriteLine("无可读叶节点可供抽样。");
                    return 0;
                }
                List<PValue> values;
                if (driver.Read(names, out values))
                {
                    System.Console.WriteLine("读抽样 " + names.Count + " 个:");
                    for (int i = 0; i < names.Count; i++)
                        System.Console.WriteLine("  " + names[i] + " = " + values[i]);
                }
                else
                {
                    System.Console.WriteLine("读失败: " + driver.LastErrorText);
                }

                // 5. 写用法示例（默认不执行，避免改动用户 PLC）:
                //   driver.WriteByText("DB1.Start", "true");          // 文本写，按符号类型自动解析
                //   driver.Write("DB1.Speed", new ValueReal(12.5f));  // 类型化值写
                return 0;
            }
            finally
            {
                driver.Disconnect();   // 幂等；Dispose() 亦等价（释放链路、保留符号树）
            }
        }
    }
}