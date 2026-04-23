using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Klondike.Entities;

namespace Klondike.LevelGeneration {
    /// <summary>
    /// 批量随机发牌（或自 <c>--from-deals</c> / YAML <c>dealsInputPath</c> 读入的每行牌串）→ 求解 → 仅当 <see cref="ESolveResult.Solved"/> 或 <see cref="ESolveResult.Minimal"/> 且通过筛选时写入输出文件。
    /// 每局五行（末行为空行分隔）：牌局串、A/2/K 下标、<see cref="Board.MovesMadeOutput"/> 走法、一行「执行序列步数（<see cref="SolveDetail.Moves"/>/<see cref="Board.MovesMade"/>）+ 空格 + 七列盖牌全翻开时的同口径累计步数」（见 <see cref="DealReplayMetrics.AllTableauFaceUpStepTotal"/>，未全翻开为 -1）。可选 <c>parallelism</c> / <c>--parallel</c>：<see cref="Task.Run(Action)"/> 在线程池上起 <c>dop</c> 名工作者，共享计数器领取下一局 <c>t</c>（跑完一局再领下一局；避免对 <c>t</c> 区间做静态分块）；合格局在同一把锁内立即写入两路输出并 <see cref="StreamWriter.Flush"/> 与底层 <see cref="FileStream.Flush(bool)"/>（<c>true</c>）以降低中途崩溃丢局风险（完成先后，不保 <c>t</c> 序）。
    /// </summary>
    public static class LevelGenerateRunner {
        public static void Run(string[] args, int startIndex) {
            var p = LevelGenerationRunParameters.CreateDefault();
            var i = startIndex;

            while (i < args.Length && args[i] == "--config") {
                if (i + 1 >= args.Length) {
                    Console.WriteLine("--config 需要指定 YAML 配置文件路径（.yaml 或 .yml）。");
                    PrintHelp();
                    return;
                }

                string path = args[++i];

                try {
                    var cfg = LevelGenerationConfig.Load(path);
                    p.ApplyYaml(cfg);
                    Console.WriteLine($"已载入关卡生成配置: {Path.GetFullPath(path)}");
                } catch (Exception ex) {
                    Console.WriteLine($"读取配置失败: {path}");
                    Console.WriteLine(ex.Message);
                    return;
                }

                i++;
            }

            if (!TryParseCliArgs(args, i, p)) {
                return;
            }

            Execute(p);
        }

        /// <summary>
        /// 解析关卡生成命令行；筛选类参数值为 <c>L,R</c>，语义见 <see cref="IntRangeFilter"/>，与 YAML <c>filters</c> 字段一一对应。
        /// </summary>
        static bool TryParseCliArgs(string[] args, int startIndex, LevelGenerationRunParameters p) {
            IntRangeFilter parsed;

            for (var i = startIndex; i < args.Length; i++) {
                string a = args[i];

                if (a == "--attempts" && i + 1 < args.Length && int.TryParse(args[++i], out int n)) {
                    p.Attempts = Math.Max(1, n);
                } else if ((a == "--out" || a == "-O") && i + 1 < args.Length) {
                    p.OutPath = args[++i];
                } else if (a == "--from-deals" && i + 1 < args.Length) {
                    p.DealsInputPath = args[++i];
                } else if (a == "-D" && i + 1 < args.Length && int.TryParse(args[++i], out int d)) {
                    p.DrawCount = d;
                } else if (a == "-S" && i + 1 < args.Length && int.TryParse(args[++i], out int s)) {
                    p.MaxStates = s;
                } else if (a == "--max-rounds" && i + 1 < args.Length && int.TryParse(args[++i], out int mr)) {
                    p.MaxRounds = mr;
                } else if ((a == "--parallel") && i + 1 < args.Length && int.TryParse(args[++i], out int par)) {
                    p.Parallelism = par;

                // —— 筛选（下一参数均为 "L,R"，写入 p.Filters，最终由 LevelGenerationFilters.Passes 判定）——
                } else if (a == "--filter-key-ace-cover-depth"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.KeyAceCoverDepth = parsed;
                } else if (a == "--filter-key-ace-cover-count"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.KeyAceCoverCount = parsed;
                } else if (a == "--filter-key-two-cover-depth"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.KeyTwoCoverDepth = parsed;
                } else if (a == "--filter-key-two-cover-count"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.KeyTwoCoverCount = parsed;
                } else if (a == "--filter-key-king-cover-depth"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.KeyKingCoverDepth = parsed;
                } else if (a == "--filter-key-king-cover-count"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.KeyKingCoverCount = parsed;
                } else if (a == "--filter-first-reveal"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.FirstRevealTotalSteps = parsed;
                } else if (a == "--filter-solve-moves"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.SolveMovesMade = parsed;
                } else if (a == "--filter-all-revealed"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.AllTableauFaceUpSteps = parsed;
                } else if (a == "--filter-stock-aces"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.StockAceCount = parsed;
                } else if (a == "--filter-visible-aces"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.TableauVisibleAceCount = parsed;
                } else if (a == "--filter-movable-tableau"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.ImmediatelyMovableFromTableau = parsed;
                } else if (a == "--filter-facedown-triple-samecolor"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.FaceDownTripleSameColorWindowCount = parsed;
                } else if (a == "--filter-facedown-quadruple-samecolor"
                           && i + 1 < args.Length
                           && IntRangeFilter.TryParse(args[++i], out parsed)) {
                    p.Filters.FaceDownQuadrupleSameColorWindowCount = parsed;
                } else if (a == "--help" || a == "-h") {
                    PrintHelp();
                    return false;
                } else {
                    Console.WriteLine($"未知或无效参数: {a}");
                    PrintHelp();
                    return false;
                }
            }

            return true;
        }

        /// <summary>第 <paramref name="t"/> 次尝试；合格则 <paramref name="block"/> 为写入用文本块（含局末空行）并返回 <c>true</c>。</summary>
        static bool TryBuildQualifiedBlock(LevelGenerationRunParameters p, int t, out string block, out string onlyResultBlock) {
            block = string.Empty;
            onlyResultBlock = string.Empty;

            Console.WriteLine($"开始第 {t + 1} 局。");

            var board = new Board(p.DrawCount) {
                AllowFoundationToTableau = true
            };

            var seed = (int)DateTime.UtcNow.Ticks;

            if (p.CardWeights != null) {
                board.ShuffleCardWeight(seed + t, p.CardWeights);
            } else {
                board.ShuffleCardWeight(seed + t);
            }

            return TryQualifyAfterDeal(p, board, out block, out onlyResultBlock);
        }

        /// <summary>
        /// 当前 <paramref name="board"/> 已处于待发牌/开局布局（随机洗牌或 <see cref="Board.SetDeal"/> 之后）；通过静态与求解筛选则组块返回 <c>true</c>。
        /// </summary>
        static bool TryQualifyAfterDeal(LevelGenerationRunParameters p, Board board, out string block, out string onlyResultBlock) {
            block = string.Empty;
            onlyResultBlock = string.Empty;

            DealStaticMetrics stat = DealAnalyzer.ComputeStatic(board);

            if (!p.Filters.PassesStatic(stat)) {
                return false;
            }

            string dealLine = board.GetDeal(false);
            string keyDeckIndicesLine = board.GetKeyRankDeckIndexSummary();

            var maxMoves = p.Filters.SolveMovesMade.Active ? p.Filters.SolveMovesMade.RightInclusive : 250;
            SolveDetail detail = board.Solve(maxMoves, p.MaxRounds, p.MaxStates);

            if (detail.Result != ESolveResult.Solved && detail.Result != ESolveResult.Minimal) {
                return false;
            }

            if (p.Filters.SolveMovesMade.Active && detail.Moves <= p.Filters.SolveMovesMade.LeftOpen) {
                return false;
            }

            Move[] solution = board.RecordedMoves.ToArray();

            if (solution.Length == 0) {
                return false;
            }

            board.Reset();
            DealReplayMetrics replay = DealAnalyzer.ComputeReplay(board, solution);

            if (!p.Filters.PassesRuntime(replay, detail.Moves)) {
                return false;
            }

            var sb = new StringBuilder();
            sb.AppendLine(dealLine);
            sb.AppendLine(keyDeckIndicesLine);
            sb.AppendLine($"总步数: {detail.Moves}  |  Solution Length：{solution.Length}  |  所有盖牌被翻开时走过的步数(old)：{replay.AllTableauFaceUpStepTotal}  |  所有盖牌被翻开时走过的步数：{detail.MovesMadeWhenAllTableauHiddenRevealed}");
            sb.AppendLine($"执行序列：{board.MovesMadeOutput.TrimEnd()}");
            sb.AppendLine();
            block = sb.ToString();

            var sb2 = new StringBuilder();
            sb2.AppendLine(dealLine);
            onlyResultBlock = sb2.ToString();
            return true;
        }

        /// <summary>解析并求解文件中的单行牌局；牌串非法返回 <c>false</c>（不向输出写入）。</summary>
        static bool TryBuildQualifiedBlockFromDealLine(LevelGenerationRunParameters p, string rawLine, int sourceLineNumber, out string block, out string onlyResultBlock) {
            block = string.Empty;
            onlyResultBlock = string.Empty;

            Console.WriteLine($"开始文件第 {sourceLineNumber} 行牌局。");

            var board = new Board(p.DrawCount) {
                AllowFoundationToTableau = true
            };

            if (!board.SetDeal(rawLine)) {
                Console.WriteLine($"文件第 {sourceLineNumber} 行：牌串无法解析为完整 52 张牌布局，已跳过。");
                return false;
            }

            return TryQualifyAfterDeal(p, board, out block, out onlyResultBlock);
        }

        static void Execute(LevelGenerationRunParameters p) {
            if (!string.IsNullOrWhiteSpace(p.DealsInputPath)) {
                ExecuteFromDealsFile(p);
                return;
            }

            var wall = Stopwatch.StartNew();
            var (outPath1, outPath2) = ResolveLevelGenerationOutputPath(p.OutPath);
            int tried = 0;
            int qualified = 0;
            string dir = Path.GetDirectoryName(outPath1);

            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            using var writer = new StreamWriter(outPath1, append: true, Encoding.UTF8);
            using var writer2 = new StreamWriter(outPath2, append: true, Encoding.UTF8);

            if (p.Parallelism == 1) {
                for (var t = 0; t < p.Attempts; t++) {
                    tried++;
                    
                    if (!TryBuildQualifiedBlock(p, t, out string block, out string onlyResultBlock)) {
                        continue;
                    }

                    qualified++;
                    writer.Write(block);
                    writer.Flush();
                    writer2.Write(onlyResultBlock);
                    writer2.Flush();
                }
            } else {
                int dop = p.Parallelism <= 0 ? System.Math.Max(1, Environment.ProcessorCount) : p.Parallelism;
                tried = p.Attempts;

                var writeLock = new object();
                int qualifiedWritten = 0;

                // 不用 Parallel.For(0, Attempts) 对索引静态分块；用线程池上 dop 个 Task，Interlocked 领下一局 t。
                int nextT = -1;
                var workers = new Task[dop];

                for (var w = 0; w < dop; w++) {
                    workers[w] = Task.Run(() => {
                        while (true) {
                            int t = Interlocked.Increment(ref nextT);

                            if (t >= p.Attempts) {
                                break;
                            }

                            if (!TryBuildQualifiedBlock(p, t, out string block, out string onlyResultBlock)) {
                                continue;
                            }

                            lock (writeLock) {
                                writer.Write(block);
                                writer.Flush();
                                writer2.Write(onlyResultBlock);
                                writer2.Flush();
                            }

                            Interlocked.Increment(ref qualifiedWritten);
                        }
                    });
                }

                Task.WaitAll(workers);
                qualified = qualifiedWritten;
            }

            wall.Stop();
            Console.WriteLine($"已尝试 {tried} 局；求解为 Solved/Minimal 且通过筛选并写入: {qualified} 局。");
            Console.WriteLine($"输出文件: {outPath1}");
            Console.WriteLine($"总耗时: {wall.Elapsed}");
        }

        /// <summary>自 <see cref="LevelGenerationRunParameters.DealsInputPath"/> 读入每行一局，筛选与双文件输出口径同 <see cref="Execute"/>。</summary>
        static void ExecuteFromDealsFile(LevelGenerationRunParameters p) {
            string inPath = Path.GetFullPath(p.DealsInputPath.Trim());

            if (!File.Exists(inPath)) {
                Console.WriteLine($"找不到输入牌局文件: {inPath}");
                return;
            }

            string[] rawLines = File.ReadAllLines(inPath, Encoding.UTF8);
            var deals = new List<(int lineNumber, string dealLine)>();

            for (var i = 0; i < rawLines.Length; i++) {
                string s = rawLines[i].Trim();

                if (s.Length == 0) {
                    continue;
                }

                if (s[0] == '#') {
                    continue;
                }

                deals.Add((i + 1, s));
            }

            if (deals.Count == 0) {
                Console.WriteLine($"文件中无有效牌局行（已忽略空行与 # 开头注释）: {inPath}");
                return;
            }

            var wall = Stopwatch.StartNew();
            var (outPath1, outPath2) = ResolveLevelGenerationOutputPath(p.OutPath);
            int tried = 0;
            int qualified = 0;
            string dir = Path.GetDirectoryName(outPath1);

            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            using var writer = new StreamWriter(outPath1, append: true, Encoding.UTF8);
            using var writer2 = new StreamWriter(outPath2, append: true, Encoding.UTF8);

            if (p.Parallelism == 1) {
                for (var k = 0; k < deals.Count; k++) {
                    tried++;
                    (int lineNumber, string dealLine) = deals[k];

                    if (!TryBuildQualifiedBlockFromDealLine(p, dealLine, lineNumber, out string block, out string onlyResultBlock)) {
                        continue;
                    }

                    qualified++;
                    writer.Write(block);
                    writer.Flush();
                    writer2.Write(onlyResultBlock);
                    writer2.Flush();
                }
            } else {
                int dop = p.Parallelism <= 0 ? System.Math.Max(1, Environment.ProcessorCount) : p.Parallelism;
                tried = deals.Count;

                var writeLock = new object();
                int qualifiedWritten = 0;
                int nextK = -1;
                var workers = new Task[dop];

                for (var w = 0; w < dop; w++) {
                    workers[w] = Task.Run(() => {
                        while (true) {
                            int k = Interlocked.Increment(ref nextK);

                            if (k >= deals.Count) {
                                break;
                            }

                            (int lineNumber, string dealLine) = deals[k];

                            if (!TryBuildQualifiedBlockFromDealLine(p, dealLine, lineNumber, out string block, out string onlyResultBlock)) {
                                continue;
                            }

                            lock (writeLock) {
                                writer.Write(block);
                                writer.Flush();
                                writer2.Write(onlyResultBlock);
                                writer2.Flush();
                            }

                            Interlocked.Increment(ref qualifiedWritten);
                        }
                    });
                }

                Task.WaitAll(workers);
                qualified = qualifiedWritten;
            }

            wall.Stop();
            Console.WriteLine($"自文件已处理 {tried} 行牌局；求解为 Solved/Minimal 且通过筛选并写入: {qualified} 局。");
            Console.WriteLine($"输入: {inPath}");
            Console.WriteLine($"输出文件: {outPath1}");
            Console.WriteLine($"总耗时: {wall.Elapsed}");
        }

        /// <summary>
        /// <paramref name="userPath"/> 仅含文件名、无目录时，目录为 <see cref="AppContext.BaseDirectory"/>；
        /// 最终文件名在主名与扩展名之间插入 <c>_yyyyMMdd-HHmmss-fff</c>，每次运行不同，避免互相覆盖。
        /// </summary>
        private static (string outPath1, string outPath2) ResolveLevelGenerationOutputPath(string userPath) {
            if (string.IsNullOrWhiteSpace(userPath)) {
                userPath = "qualified_deals.txt";
            }

            userPath = userPath.Trim();
            string fileName = Path.GetFileName(userPath);
            string directoryPart = Path.GetDirectoryName(userPath);

            string resolvedDirectory;

            if (string.IsNullOrEmpty(directoryPart)) {
                resolvedDirectory = AppContext.BaseDirectory;
            } else {
                resolvedDirectory = Path.GetFullPath(directoryPart);
            }

            if (string.IsNullOrEmpty(fileName)) {
                fileName = "qualified_deals.txt";
            }

            string stem = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);

            if (string.IsNullOrEmpty(stem)) {
                stem = "qualified_deals";
            }

            if (string.IsNullOrEmpty(extension)) {
                extension = ".txt";
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var stampedName1 = $"{stem}_{stamp}{extension}";
            var stampedName2 = $"{stem}_{stamp}_result{extension}";
            var outPath1 = Path.GetFullPath(Path.Combine(resolvedDirectory, stampedName1));
            var outPath2 = Path.GetFullPath(Path.Combine(resolvedDirectory, stampedName2));
            return (outPath1, outPath2);
        }

        private static void PrintHelp() {
            Console.WriteLine(
                """
                关卡生成模式（首参数须为 --generate）

                Klondike --generate [--config 路径.yaml|.yml]… [选项…]

                --config PATH         读取 YAML 配置（UTF-8，支持 # 注释）；扩展名须为 .yaml 或 .yml；可多次指定，后读入的覆盖同名字段；再之后的命令行选项仍可覆盖
                --from-deals PATH      从 UTF-8 文本读入牌局：每行一局，格式同 Board.SetDeal（字母三位空格分隔或数字六位串）；空行与以 # 开头的行忽略。指定后不再随机发牌，也不再使用 --attempts 行数（以文件内有效行数为准）。YAML 中对应字段 dealsInputPath
                --attempts N          尝试局数（默认 1000）；与 --from-deals 互斥（从文件读入时忽略）
                --out PATH            仅文件名无目录时写到可执行文件同目录；每次运行在主文件名后加 _yyyyMMdd-HHmmss-fff 再扩展名；合格局追加写入（默认 qualified_deals.txt）。每局：牌局串、m_Deck 中 A/2/K 下标、走法、一行「执行序列步数（SolveDetail.Moves/Board.MovesMade）空格 七列盖牌全翻开同口径累计步数」（未全翻开为 -1）、再空一行
                -D #                  每次翻库存张数
                -S #                  求解最大结点数
                --max-rounds #        传入 Board.Solve 的 maxRounds（默认 15）；maxMoves 固定 250（与 Board.Solve 默认一致）
                --parallel N          并行尝试局数：1 顺序（默认）；0 用逻辑处理器数；大于 1 为最大并行工作者数。每局独立 Board；局号 t 由线程池上 N 个任务共享计数器领取（先跑完先接下一局）。并行时每有一局合格即加锁写入两输出文件并 Flush（含尽量刷盘），降低中途崩溃丢局；写入顺序按完成先后（不保 t 序）

                发牌：始终使用 Board.ShuffleCardWeight；第 t 次尝试（0-based）种子为 t；52 维权重在配置文件的 cardWeights 中设置（省略则全 1）。

                筛选（左开右闭 (L,R]，L==R 表示等于 L；未指定则不筛该项）：
                盖牌 A/2/K（各点数独立）：须同时给出「张数」筛才生效。深度筛可选；未给深度筛时凡该点数的盖牌均计入张数。
                --filter-key-ace-cover-depth L,R    盖牌 A：被盖住张数 first-j 落入 (L,R] 才计入张数
                --filter-key-ace-cover-count L,R    计入的盖牌 A 的张数须在 (L,R]
                --filter-key-two-cover-depth L,R    同上，点数为 2
                --filter-key-two-cover-count L,R
                --filter-key-king-cover-depth L,R   同上，点数为 K
                --filter-key-king-cover-count L,R
                --filter-first-reveal L,R        首次由暗变明时的累计执行序列步数（与 Board.MovesMade 口径一致）
                --filter-solve-moves L,R         通关的执行序列步数（SolveDetail.Moves，同 Board.MovesMade；非 RecordedMoves 条数）
                --filter-all-revealed L,R        七列盖牌全翻开时的累计执行序列步数（同上口径）
                --filter-stock-aces L,R          库存 A 的张数
                --filter-visible-aces L,R        桌面明牌区 A 的张数
                --filter-movable-tableau L,R     开局可移动桌面走法条数
                --filter-facedown-triple-samecolor L,R     七列盖牌中「存在连续 3 张同色（全红或全黑）」的滑动窗个数（可重叠）
                --filter-facedown-quadruple-samecolor L,R  同上，连续 4 张同色

                入库条件：仅当 Solve 返回 Solved 或 Minimal 且通过上述筛选。

                走法行格式见 Board.MovesMadeOutput（@ 表示 talon 翻动，其后为各 Move 的字母对）。

                示例：LevelGeneration/levelgen.example.yaml
                """
            );
        }
    }
}