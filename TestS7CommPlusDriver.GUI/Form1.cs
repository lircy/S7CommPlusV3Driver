using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using S7CommPlusDriver;

namespace TestS7CommPlusDriver.GUI
{
    /// <summary>
    /// 西门子 S7CommPlus 品牌专用 GUI demo: 全程品牌原生 API —— 直接引用品牌驱动程序集,
    /// 连接走原生 Connect(host, port, password, username) (凭据可选 + UseSecureCommunication),
    /// 建树走原生 Browse(符号路径) → SymbolNode 逐层懒展开 (根层 = 块 + 五个固定区, 与另四家同一入口),
    /// 节点 key 即 SymbolPath, 读写走原生 Read/Write(PValue)/WriteByText, 掉线走原生 ConnectionLost (无参委托),
    /// 不引用 DriverContracts, 也不碰协议侧类型信息 (类型与权限都用原生 SymbolNode / VarType / AccessRight / PValue)。
    /// 树节点文本只有名字: 类型选中时回填"数据类型"框 (VarType 枚举名, 数组层给 "Array of 元素类型"),
    /// 权限不进节点名, 只在读写前与操作类型不匹配时弹窗提示 (提示后照常执行)。
    /// </summary>
    public partial class Form1 : Form
    {
        private readonly S7CommPlusConnection _native;
        private bool _busy;

        public Form1()
        {
            InitializeComponent();
            _native = new S7CommPlusConnection();
            // ILogger 注入 (公共属性): 驱动内部日志进日志区
            _native.Logger = new GuiLogger(this);
            // 掉线/重连事件 (原生 EventHandler 三件套, 五家同形)。驱动缺省 Enabled=false,
            // 品牌 GUI 打开它, 拔网现场即可直接看到判死 → 退避重连 → 恢复这条链。
            _native.Reconnect.Enabled = true;
            _native.ConnectionLost += (s, ev) => AppendLog(">>> ConnectionLost fired (掉线, 重连开始前)");
            _native.Reconnecting += (s, ev) => AppendLog(">>> Reconnecting fired (第 " + _native.ReconnectAttempts + " 次尝试)");
            _native.Reconnected += (s, ev) => AppendLog(">>> Reconnected fired (重连成功)");
            SetStatus("驱动已就绪: " + _native.GetType().FullName);
        }

        // ============================== 连接 ==============================

        private void btnConnect_Click(object sender, EventArgs e)
        {
            RunBusy(() =>
            {
                // 品牌专属: 凭据可选 (参数顺序 username 在前), port=0 走品牌默认 102
                _native.UseSecureCommunication = checkBoxUseSecureCommunication.Checked;
                string user = tbUser.Text.Trim();
                string pwd = tbPwd.Text.Trim();
                bool ok = _native.Connect(tbHost.Text.Trim(), 0, user, pwd);
                AppendLog("Connect(" + tbHost.Text.Trim() + ", 0, username, password) = " + ok
                          + (user.Length > 0 ? " (用户 " + user + ")" : " (无凭据)")
                          + " (Secure=" + _native.UseSecureCommunication + ")");
                InvokeIfNeeded(() =>
                {
                    btnConnect.Enabled = !ok;
                    btnDisconnect.Enabled = ok;
                    checkBoxUseSecureCommunication.Enabled = !ok;
                    SetStatus(ok ? "已连接 " + tbHost.Text.Trim() : "连接失败 " + tbHost.Text.Trim());
                });
                return ok;
            });
        }

        private void btnDisconnect_Click(object sender, EventArgs e)
        {
            RunBusy(() =>
            {
                _native.Disconnect();
                InvokeIfNeeded(() =>
                {
                    btnConnect.Enabled = true;
                    btnDisconnect.Enabled = false;
                    checkBoxUseSecureCommunication.Enabled = true;
                    SetStatus("已断开");
                });
                AppendLog("已断开");
                return true;
            });
        }

        // ============================== 符号树 ==============================

        private void btnBrowseFile_Click(object sender, EventArgs e)
        {
            openFileDialog.Filter = "TIA Portal 工程 (*.ap??;*.zap??)|*.ap??;*.zap??|所有文件 (*.*)|*.*";
            if (openFileDialog.ShowDialog(this) == DialogResult.OK)
                tbProject.Text = openFileDialog.FileName;
        }

        private void btnLoadFile_Click(object sender, EventArgs e)
        {
            string file = tbProject.Text.Trim();
            if (!File.Exists(file)) { AppendLog("工程文件不存在: " + file); return; }
            RunBusy(() =>
            {
                bool ok = _native.LoadSymbolsFromFile(file) == 0;
                AppendLog("LoadSymbolsFromFile(" + Path.GetFileName(file) + ") = " + ok);
                if (ok) FillTree();
                return ok;
            });
        }

        private void btnOnlineTree_Click(object sender, EventArgs e)
        {
            RunBusy(() =>
            {
                bool ok = _native.LoadSymbolsFromPLC();
                AppendLog("LoadSymbolsFromPLC() = " + ok + (ok ? "" : " (该目标可能不支持在线取树, 已加载的离线树不受影响)"));
                if (ok) FillTree();
                return ok;
            });
        }

        // ============================== 符号树 (Browse → SymbolNode, 逐层点开才取) ==============================

        /// <summary>
        /// 树节点标签: 只挂驱动给的 <see cref="SymbolNode"/> (SymbolPath 即按名读写的 key), PLC 根没有节点。
        /// 占位子节点不带标签 (Tag == null), 与"已展开过"区分。
        /// </summary>
        private sealed class TreeTag
        {
            public SymbolNode Node;
            public bool IsPlc;
            public int PlcIndex;
            public string PlcName;
            /// <summary>读写与取下级用的符号路径; PLC 根是导航节点, 没有路径可给。</summary>
            public string Key { get { return Node == null ? null : Node.SymbolPath; } }
            /// <summary>要不要挂展开箭头: PLC 根按块表/固定区展开, 其余看驱动给的 IsContainer。</summary>
            public bool Expandable { get { return IsPlc || (Node != null && Node.IsContainer); } }
        }

        /// <summary>建树时叶表所属活动 PLC (多 PLC 工程展开别的 PLC 要先 SelectPlc 换叶表)。</summary>
        private int _activePlcIndex;

        private void FillTree()
        {
            // 装载 (离线工程 / 在线取树) 已经把叶表物化, 这里只向驱动要树: 根层 = 块表 + 五个固定区,
            // 类型与权限都在同一张 SymbolNode 里, 与读写用的是同一份符号路径。
            List<SymbolNode> roots = _native.Browse(null);
            if (roots == null || roots.Count == 0)
            {
                AppendLog("驱动 Browse(null) 没给出根节点 (符号树还没装载?), 树未刷新");
                return;
            }
            List<SymbolNode> leaves = _native.LoadAllSymbolicInfo();
            _activePlcIndex = 0;
            AppendLog("叶 " + (leaves == null ? 0 : leaves.Count) + " 个, 根层 " + roots.Count
                      + " 个节点 (块 + 五个固定区)");
            InvokeIfNeeded(() =>
            {
                treeSymbols.BeginUpdate();
                try
                {
                    treeSymbols.Nodes.Clear();
                    List<string> plcs = _native.GetListOfPlcs() ?? new List<string>();
                    if (plcs.Count > 1)
                    {
                        // 多 PLC 工程: 每个 PLC 一个根, 块/区在展开时才取 (活动 PLC 随展开切换)。
                        for (int i = 0; i < plcs.Count; i++)
                        {
                            TreeNode plcNode = AddNode(treeSymbols.Nodes,
                                new TreeTag { IsPlc = true, PlcIndex = i, PlcName = plcs[i] }, plcs[i]);
                            plcNode.Expand();
                        }
                    }
                    else
                    {
                        string name = plcs.Count == 1 ? plcs[0] : "(PLC)";
                        TreeNode root = AddNode(treeSymbols.Nodes,
                            new TreeTag { IsPlc = true, PlcIndex = 0, PlcName = name }, name);
                        ExpandPlc(root);
                        root.Expand();
                    }
                }
                finally
                {
                    treeSymbols.EndUpdate();
                }
                SetStatus("符号树已加载: 顶层 " + treeSymbols.Nodes.Count + " 个节点");
            });
        }

        /// <summary>PLC 节点展开: 根层直接问驱动要 (块与五个固定区都在 Browse(null) 里)。</summary>
        private void ExpandPlc(TreeNode plcNode)
        {
            TreeTag plcTag = (TreeTag)plcNode.Tag;
            if (!EnsureActivePlc(plcTag.PlcIndex, plcTag.PlcName)) return;

            // 展开即替换占位符: 直接调用 (FillTree 单 PLC 路径) 时也要先清, 否则 "Loading..." 会留在首位。
            plcNode.Nodes.Clear();
            List<SymbolNode> roots = BrowseChildren(null, plcNode);
            treeSymbols.BeginUpdate();
            try
            {
                foreach (SymbolNode node in roots) AddChild(plcNode.Nodes, node, plcTag.PlcIndex, plcTag.PlcName);
            }
            finally
            {
                treeSymbols.EndUpdate();
            }
            AppendLog(plcTag.PlcName + ": 顶层 " + roots.Count + " 个节点 (块 + 五个固定区)");
        }

        /// <summary>把活动 PLC 切到指定台 (驱动叶表按活动 PLC 出, 符号路径剥了 PLC 前缀, 两台同名路径相同);
        /// 已是活动台则不动, 切换失败记日志回 false。展开成员/选中节点/读写前都须先落到节点所属台, 否则控制器间串叶。</summary>
        private bool EnsureActivePlc(int plcIndex, string plcName)
        {
            if (plcIndex == _activePlcIndex) return true;
            if (_native.SelectPlc(plcName) != 0)
            {
                AppendLog("SelectPlc(" + plcName + ") 失败, 该 PLC 的变量类型/权限不可用");
                return false;
            }
            _activePlcIndex = plcIndex;
            AppendLog("活动 PLC 已切到 " + plcName);
            return true;
        }

        /// <summary>容器节点预置占位子节点以显示展开箭头; 节点文本只有名字。</summary>
        private static TreeNode AddNode(TreeNodeCollection parent, TreeTag tag, string text)
        {
            TreeNode node = parent.Add(text);
            node.Tag = tag;
            if (tag.Expandable) node.Nodes.Add(new TreeNode("Loading..."));
            return node;
        }

        private void treeSymbols_BeforeExpand(object sender, TreeViewCancelEventArgs e)
        {
            TreeNode node = e.Node;
            // 仅当子节点是占位符时才展开 (已展开过则跳过)
            if (node == null || node.Nodes.Count != 1 || node.Nodes[0].Tag != null) return;
            TreeTag tag = node.Tag as TreeTag;
            if (tag == null) return;
            if (tag.IsPlc) { ExpandPlc(node); return; }
            ExpandMembers(node, tag);
        }

        /// <summary>
        /// 点开容器才取下一层: 块成员、固定区成员、结构体成员、数组元素、元素的下级
        /// 全走驱动 Browse(符号路径) 这一个入口 —— GUI 一个下标都不拼, 也不认协议侧的类型信息句柄。
        /// </summary>
        private void ExpandMembers(TreeNode node, TreeTag tag)
        {
            // 先切到节点所属 PLC 再 Browse: 驱动只认活动 PLC 的叶表, 不切台会拿到别台同名路径的叶 (串叶)。
            if (!EnsureActivePlc(tag.PlcIndex, tag.PlcName)) return;
            List<SymbolNode> children = BrowseChildren(tag.Key, node);
            node.Nodes.Clear();
            treeSymbols.BeginUpdate();
            try
            {
                foreach (SymbolNode child in children) AddChild(node.Nodes, child, tag.PlcIndex, tag.PlcName);
            }
            finally
            {
                treeSymbols.EndUpdate();
            }
        }

        /// <summary>问驱动取一层子节点; 失败只记日志并清掉占位符, 不给树留一个打不开的空箭头。</summary>
        private List<SymbolNode> BrowseChildren(string parentPath, TreeNode forNode)
        {
            try
            {
                return _native.Browse(parentPath) ?? new List<SymbolNode>();
            }
            catch (Exception ex)
            {
                AppendLog("展开 " + forNode.Text + " 失败: " + ex.Message);
                forNode.Nodes.Clear();
                return new List<SymbolNode>();
            }
        }

        /// <summary>挂一个子节点: 名称、类型与权限一律取驱动给的那份 SymbolNode; 所属 PLC 随父节点传下来,
        /// 子树每个节点都记得自己属哪台, 展开/选中/读写据此切活动 PLC。</summary>
        private static void AddChild(TreeNodeCollection parent, SymbolNode node, int plcIndex, string plcName)
        {
            AddNode(parent, new TreeTag { Node = node, PlcIndex = plcIndex, PlcName = plcName }, node.Name);
        }

        /// <summary>类型框: 叶给 VarType 名, 数组分组层给 "Array of 元素类型", 块/区/PLC 根留空。
        /// 口径同 2026-11-20 #97 定的"类型框一律按声明回填, 不因是容器而清空",
        /// 只是这一份类型标记现在由驱动按层级给 (ArrayDataType 是数组元素线级类型)。</summary>
        private static string TypeText(SymbolNode node)
        {
            if (node == null) return string.Empty;
            if (node.Datatype == VarType.ARRAY && node.ArrayDataType != VarType.UNDEFINED)
                return "Array of " + node.ArrayDataType;
            return node.Datatype == VarType.UNDEFINED ? string.Empty : node.Datatype.ToString();
        }

        private void treeSymbols_AfterSelect(object sender, TreeViewEventArgs e)
        {
            TreeTag tag = e.Node == null ? null : e.Node.Tag as TreeTag;
            if (tag == null)
            {
                tbSymbol.Text = string.Empty;
                tbDatatype.Text = string.Empty;
                return;
            }
            // 选中即把活动 PLC 切到该节点所属台: 读写框里的符号路径剥了 PLC 前缀, 两台同名路径相同,
            // 不切台就会读写到别台同名叶。PLC 根 (IsPlc) 也带 PlcIndex/PlcName, 同样切。
            EnsureActivePlc(tag.PlcIndex, tag.PlcName);
            tbSymbol.Text = tag.Key ?? string.Empty;
            // 类型框一律按驱动给的那份类型回填, 不因"是容器"清空: 数组分组层给元素类型 (它自身不可寻址,
            // 叶表里没有这一行), 块/区/PLC 根没有类型可给 → 空串。
            tbDatatype.Text = TypeText(tag.Node);
        }

        /// <summary>
        /// 读写前的权限提示: 节点名里不带权限, 所以只在"目标就是当前选中的树节点、且它是驱动叶表里的
        /// 可寻址变量"时弹窗提示 (容器不是变量, 按名寻址本来就不命中)。提示后照常执行 —— 权限判断给的是
        /// 工程声明, 真正的裁判还是设备返回值。
        /// </summary>
        private void WarnAccessMismatch(string symbol, bool writing)
        {
            TreeNode selected = treeSymbols.SelectedNode;
            TreeTag tag = selected == null ? null : selected.Tag as TreeTag;
            if (tag == null || tag.Node == null || tag.Node.IsContainer || tag.Key != symbol) return;
            string message = null;
            if (tag.Node.Access == AccessRight.None) message = "变量网络不公开 (HMI 不可访问)";
            else if (writing && tag.Node.Access == AccessRight.Read) message = "变量只读不可写";
            if (message == null) return;
            AppendLog("权限提示: " + symbol + " —— " + message + " (仍按操作请求发出)");
            MessageBox.Show(this, message + "。" + Environment.NewLine + Environment.NewLine + "变量: " + symbol,
                "权限提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // ============================== 读写 ==============================

        private void btnRead_Click(object sender, EventArgs e)
        {
            string symbol = tbSymbol.Text.Trim();
            if (symbol.Length == 0) { AppendLog("请先选中符号树变量或输入符号路径"); return; }
            WarnAccessMismatch(symbol, false);
            RunBusy(() =>
            {
                if (!EnsureConnected()) return false;
                List<PValue> values;
                // 原生批量读 (单元素清单即单点读); 类型码未被原生 PValue 覆盖时该项为 ValueNull
                bool ok = _native.Read(new List<string> { symbol }, out values);
                string text = ok && values != null && values.Count > 0
                    ? values[0].GetType().Name + " " + values[0] : "<读取失败>";
                AppendLog("读 " + symbol + " = " + text + " (ok=" + ok + ")");
                return ok;
            });
        }

        private void btnWriteText_Click(object sender, EventArgs e)
        {
            string symbol = tbSymbol.Text.Trim();
            if (symbol.Length == 0) { AppendLog("请先选中符号树变量或输入符号路径"); return; }
            string val = tbValue.Text.Trim();
            WarnAccessMismatch(symbol, true);
            RunBusy(() =>
            {
                if (!EnsureConnected()) return false;
                bool ok = _native.WriteByText(symbol, val);
                AppendLog("文本写 " + symbol + " = \"" + val + "\" -> " + ok);
                return ok;
            });
        }

        /// <summary>未连接则按界面参数自动连接 (读写前调用); 返回是否可用。</summary>
        private bool EnsureConnected()
        {
            if (_native.IsConnected) return true;
            try
            {
                _native.UseSecureCommunication = checkBoxUseSecureCommunication.Checked;
                string user = tbUser.Text.Trim();
                string pwd = tbPwd.Text.Trim();
                bool ok = _native.Connect(tbHost.Text.Trim(), 0, user, pwd);
                AppendLog("自动连接 " + tbHost.Text.Trim() + " = " + ok
                          + (user.Length > 0 ? " (用户 " + user + ")" : " (无凭据)")
                          + " (Secure=" + _native.UseSecureCommunication + ")");
                InvokeIfNeeded(() =>
                {
                    btnConnect.Enabled = !ok;
                    btnDisconnect.Enabled = ok;
                    checkBoxUseSecureCommunication.Enabled = !ok;
                });
                return ok;
            }
            catch (Exception ex)
            {
                AppendLog("自动连接失败: " + ex.Message);
                return false;
            }
        }

        private void btnWrite_Click(object sender, EventArgs e)
        {
            string symbol = tbSymbol.Text.Trim();
            if (symbol.Length == 0) { AppendLog("请先选中符号树变量或输入符号路径"); return; }
            string text = tbValue.Text;
            WarnAccessMismatch(symbol, true);
            RunBusy(() =>
            {
                if (!EnsureConnected()) return false;
                // 强类型写: 先按符号声明的类型把文本换算成原生 PValue (不发送),
                // 再走原生 Write(symbol, PValue)。换算失败即未发出, 与文本写共用同一份换算。
                PValue native;
                if (!_native.TryCreateValueFromText(symbol, text, out native))
                {
                    AppendLog("写 " + symbol + " <- \"" + text + "\" 换算失败 (未知符号/类型不支持/文本不合法)");
                    return false;
                }
                bool ok = _native.Write(symbol, native);
                AppendLog("写 " + symbol + " <- " + text + " : " + native.GetType().Name + " -> " + ok);
                return ok;
            });
        }

        // ============================== 抽样冒烟 ==============================

        private void btnSmoke_Click(object sender, EventArgs e)
        {
            RunBusy(() =>
            {
                AppendLog("---- 抽样冒烟开始 ----");
                SmokeCore();
                AppendLog("---- 抽样冒烟结束 ----");
                return true;
            });
        }

        private void SmokeCore()
        {
            // 有界广度采样 (展开预算 2000 节点): 巨型在线树全量物化会向 PLC 发
            // 海量 browse 请求打挂会话, 冒烟只用受界样本。
            List<SymbolNode> leaves = CollectByBrowse(2000, 256);
            if (leaves.Count == 0) { AppendLog("没有可用叶子, 冒烟跳过"); return; }

            var samples = leaves.Where(IsReadSample).Take(32).ToList();
            var names = samples.Select(x => x.SymbolPath).ToList();
            List<PValue> v1, v2;
            bool ok1 = TryReadBatch(names, out v1);
            if (!ok1 && names.Count > 0)
            {
                // 批量失败: 个别坏点拖垮整批, 逐标签剔除后重试
                var good = new List<string>();
                foreach (string n in names)
                {
                    List<PValue> single;
                    if (TryReadBatch(new List<string> { n }, out single)) good.Add(n);
                }
                AppendLog("批量读失败, 剔除 " + (names.Count - good.Count) + " 个坏点, 重试 " + good.Count + " 个");
                names = good;
                v1 = null;
                ok1 = names.Count > 0 && TryReadBatch(names, out v1);
            }
            v2 = null;
            bool ok2 = names.Count > 0 && TryReadBatch(names, out v2);
            // 原生 PValue 无契约 DisplayText, 一致性比对取 ToString() (各值类均有重写)
            bool consistent = ok1 && ok2 && v1.Count == v2.Count && v1.Zip(v2, (a, b) => a.ToString() == b.ToString()).All(x => x);
            AppendLog("批量读 " + names.Count + " x2: ok=" + ok1 + "/" + ok2 + " consistent=" + consistent);

            var bools = leaves.Where(x =>
                (x.Datatype == VarType.BOOL ||
                 x.Datatype == VarType.BBOOL) &&
                x.Access == AccessRight.ReadWrite).ToList();
            var rnd = new Random(20261113);
            for (int i = 0; i < bools.Count; i++) { int j = rnd.Next(i, bools.Count); var tmp = bools[i]; bools[i] = bools[j]; bools[j] = tmp; }
            int pass = 0, tried = 0;
            foreach (SymbolNode b in bools)
            {
                if (pass >= 3 || tried >= 6) break;
                tried++;
                bool orig, back, restored;
                if (!TryReadBool(b.SymbolPath, out orig)) continue;
                bool w1 = _native.WriteByText(b.SymbolPath, (!orig) ? "1" : "0");
                // 回读取不到值也要先把原值写回去: 设备在运行, 不能把它留在翻转态。
                bool backOk = TryReadBool(b.SymbolPath, out back);
                bool w2 = _native.Write(b.SymbolPath, new ValueBool(orig));
                bool restoredOk = TryReadBool(b.SymbolPath, out restored);
                if (!backOk || !restoredOk)
                {
                    AppendLog("  BOOL 往返 " + b.SymbolPath + ": 回读无值 (w1=" + w1 + ", w2=" + w2 + ")");
                    continue;
                }
                if (w1 && back == !orig && w2 && restored == orig) pass++;
                AppendLog("  BOOL 往返 " + b.SymbolPath + ": " + orig + " -> " + back + " -> " + restored
                          + " (w1=" + w1 + ", w2=" + w2 + ")");
            }
            AppendLog("BOOL 写往返: " + pass + "/" + tried);
        }

        /// <summary>抽样口径: 非容器、网络可访问的标量叶; STRING/WSTRING 变长解码另需长度头口径。</summary>
        private static bool IsReadSample(SymbolNode x)
        {
            return !x.IsContainer && x.Access != AccessRight.None && x.Datatype != VarType.UNDEFINED &&
                   x.Datatype != VarType.STRING &&
                   x.Datatype != VarType.WSTRING;
        }

        /// <summary>原生批量读: true 只代表整批事务全部成功, 项数与请求数不符按失败处理。</summary>
        private bool TryReadBatch(List<string> names, out List<PValue> values)
        {
            values = null;
            List<PValue> read;
            if (!_native.Read(names, out read) || read == null || read.Count != names.Count) return false;
            values = read;
            return true;
        }

        // 原生读成功也可以带回空值类 (ValueNull, 工程文件与实机不符时的形态), 取值必须逐项
        // 验形 —— 直接强转会让后台冒烟线程抛 InvalidCastException。
        private bool TryReadBool(string path, out bool value)
        {
            value = false;
            List<PValue> vals;
            if (!TryReadBatch(new List<string> { path }, out vals)) return false;
            ValueBool vb = vals[0] as ValueBool;
            if (vb == null) return false;
            value = vb.GetValue();
            return true;
        }

        // 无工程文件时的有界广度采样: 展开预算用尽即停, 巨型在线树绝不全量物化。
        private List<SymbolNode> CollectByBrowse(int expandBudget, int maxLeaves)
        {
            var found = new List<SymbolNode>();
            var queue = new Queue<SymbolNode>();
            foreach (SymbolNode r in _native.Browse(null)) queue.Enqueue(r);
            int expanded = 0;
            while (queue.Count > 0 && expanded < expandBudget && found.Count < maxLeaves)
            {
                SymbolNode n = queue.Dequeue();
                if (!n.IsContainer)
                {
                    if (IsReadSample(n)) found.Add(n);
                    continue;
                }
                expanded++;
                foreach (SymbolNode c in _native.Browse(n.SymbolPath)) queue.Enqueue(c);
            }
            return found;
        }

        // ============================== 公共辅助 ==============================

        /// <summary>后台执行驱动调用, 防止阻塞 UI; 期间防重入。</summary>
        private void RunBusy(Func<bool> action)
        {
            if (_busy) { AppendLog("正在执行其他操作, 请稍候"); return; }
            _busy = true;
            Task.Factory.StartNew(() =>
            {
                try { action(); }
                catch (Exception ex) { AppendLog("ERROR: " + ex); }
                finally { _busy = false; }
            }, TaskCreationOptions.LongRunning);
        }

        private void SetStatus(string text)
        {
            InvokeIfNeeded(() => { lbStatus.Text = text; });
        }

        public void AppendLog(string line)
        {
            InvokeIfNeeded(() =>
            {
                tbLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line + Environment.NewLine);
            });
        }

        private void InvokeIfNeeded(Action action)
        {
            if (IsDisposed) return;
            // BeginInvoke 而非 Invoke: 驱动的重连事件从后台线程打来, 同步 Marshal 会撞上
            // UI 线程正停在 Disconnect 的有界 Join(3000) 里, 界面白等最多 3 秒。
            try { if (InvokeRequired) BeginInvoke(action); else action(); }
            catch { /* 窗口关闭过程中的回调 */ }
        }

        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            try { _native.Disconnect(); } catch { /* 尽力断开 */ }
        }
    }

    /// <summary>演示 ILogger 注入: 驱动内部日志输出到 GUI 日志区。</summary>
    internal class GuiLogger : ILogger
    {
        private readonly Form1 _form;

        public GuiLogger(Form1 form)
        {
            _form = form;
        }

        public IDisposable BeginScope<TState>(TState state) { return null; }
        public bool IsEnabled(LogLevel logLevel) { return true; }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception exception, Func<TState, Exception, string> formatter)
        {
            if (formatter == null) return;
            string msg = formatter(state, exception);
            if (string.IsNullOrEmpty(msg)) return;
            _form.AppendLog("[驱动] [" + logLevel + "] " + msg);
        }
    }
}
