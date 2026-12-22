using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using SqlSugar;

namespace TRXWMS.BILL.WCS
{
    public sealed class OutboundCreateCommand
    {
        public SqlSugarClient Db { get; set; }
        public string ZoneCode { get; set; }
        public string SourceOrder { get; set; }
        public string LocationCode { get; set; }
        public string Container { get; set; }
        public string Target { get; set; }
        public string Remark { get; set; }
        public string HeaderCreator { get; set; }
        public int Priority { get; set; }
        public int SkuSeq { get; set; }
        public string OrderId { get; set; }
        public string TaskMode { get; set; }
        public string OrderInfo { get; set; }
        public string WorkName { get; set; }
        public string TaskCreator { get; set; }
        public bool ReserveNeedles { get; set; }
        public string ReserveOrderId { get; set; }
        public string ReserveMachineNo { get; set; }
        public string ReserveFlowName { get; set; }
        public string ReplacementAbnormalContainer { get; set; }
    }

    public sealed class OutboundCreateResult
    {
        public string HeaderId { get; set; }
        public string TaskId { get; set; }
    }

    /// <summary>
    /// 出库建单统一入口：占盒、出库单头/明细、堆垛机任务与单针预占。
    /// 调用方负责开启并提交/回滚事务。
    /// </summary>
    public static class OutboundCreationService
    {
        public static void ClaimBox(SqlSugarClient db, string zoneCode, string locationCode, string container, string editor)
        {
            if (db == null) throw new ArgumentNullException("db");

            string sql = @"UPDATE wms_base_location
                              SET OUTENABLED=0, LASTEDITOR=@EDITOR, LASTEDITTIME=NOW()
                            WHERE ZONECODE=@ZONECODE AND LOCATIONCODE=@LOCATION AND CONTAINER=@CONTAINER
                              AND OUTENABLED=1 AND ISAVIALABLE=0";
            int claimed = db.Ado.ExecuteCommand(sql, new List<SugarParameter>
            {
                new SugarParameter("@EDITOR", string.IsNullOrEmpty(editor) ? "WMS" : editor),
                new SugarParameter("@ZONECODE", string.IsNullOrEmpty(zoneCode) ? "101" : zoneCode),
                new SugarParameter("@LOCATION", locationCode),
                new SugarParameter("@CONTAINER", container)
            });
            if (claimed != 1)
                throw new InvalidOperationException("库存盒 " + container + "（库位 " + locationCode + "）已被其它出库任务占用，请稍后重试。");
        }

        public static OutboundCreateResult ClaimAndCreate(OutboundCreateCommand cmd)
        {
            if (cmd == null) throw new ArgumentNullException("cmd");
            if (cmd.Db == null) throw new ArgumentNullException("cmd.Db");

            SqlSugarClient db = cmd.Db;
            string zoneCode = string.IsNullOrEmpty(cmd.ZoneCode) ? "101" : cmd.ZoneCode;
            string taskCreator = string.IsNullOrEmpty(cmd.TaskCreator) ? "WMS" : cmd.TaskCreator;
            string sourceOrder = string.IsNullOrEmpty(cmd.SourceOrder) ? cmd.Container : cmd.SourceOrder;

            // ORDERINFO 只用于小钻工单（ENDTAXI=1002）。大钻/普通出库任务不得携带小钻订单信息，
            // 避免 WCS 领取任务时按 ORDERINFO 误匹配小钻出库单头，进而错误置 QUESTFLAG=1。
            if (!string.Equals(cmd.Target, "1002", StringComparison.Ordinal))
                cmd.OrderInfo = null;

            ClaimBox(db, zoneCode, cmd.LocationCode, cmd.Container, taskCreator);

            string headerId = Guid.NewGuid().ToString("D");
            db.Ado.ExecuteCommand(@"INSERT INTO wms_bill_putoutheader (ID,ZONECODE,SOURCEORDER,CONTAINER,CONTAINERTYPE,
                QUESTFLAG,STATE,TARGET,LOCATIONCODE,ENABLED,REMARK,CREATOR,CREATETIME,SKUSEQ,ORDERID)
                VALUES(@ID,@ZONECODE,@SOURCEORDER,@CONTAINER,'0',0,0,@TARGET,@LOCATIONCODE,1,@REMARK,@CREATOR,SYSDATE(),@SKUSEQ,@ORDERID)",
                new List<SugarParameter>
                {
                    new SugarParameter("@ID", headerId),
                    new SugarParameter("@ZONECODE", zoneCode),
                    new SugarParameter("@SOURCEORDER", sourceOrder),
                    new SugarParameter("@CONTAINER", cmd.Container),
                    new SugarParameter("@TARGET", cmd.Target),
                    new SugarParameter("@LOCATIONCODE", cmd.LocationCode),
                    new SugarParameter("@REMARK", cmd.Remark),
                    new SugarParameter("@CREATOR", cmd.HeaderCreator),
                    new SugarParameter("@SKUSEQ", cmd.SkuSeq),
                    new SugarParameter("@ORDERID", string.IsNullOrEmpty(cmd.OrderId) ? (object)DBNull.Value : cmd.OrderId)
                });

            db.Ado.ExecuteCommand(@"INSERT INTO wms_bill_putoutbody (ID,SOURCEORDER,HEADERID,ITEMCODE,LOT,TASK_NO_SN,CREATOR,CREATETIME)
                VALUES(@ID,@SOURCEORDER,@HEADERID,@ITEMCODE,'','',@CREATOR,SYSDATE())",
                new List<SugarParameter>
                {
                    new SugarParameter("@ID", Guid.NewGuid().ToString("D")),
                    new SugarParameter("@SOURCEORDER", sourceOrder),
                    new SugarParameter("@HEADERID", headerId),
                    new SugarParameter("@ITEMCODE", sourceOrder),
                    new SugarParameter("@CREATOR", cmd.HeaderCreator)
                });

            string taskId = Guid.NewGuid().ToString("D");
            db.Ado.ExecuteCommand(@"INSERT INTO wms_stocker_task (ID,CODE,ENDTAXI,CONTAINER,STARTTAXI,TYPE,STARTTIME,ZONECODE,
                SOURCEORDER,PRIORITY,STATE,CREATETIME,CREATOR,LASTEDITOR,LASTEDITTIME,SKUSEQ,TASKMODE,ORDERINFO,WORKNAME)
                VALUES(@ID,@CODE,@ENDTAXI,@CONTAINER,@STARTTAXI,2,SYSDATE(),@ZONECODE,@SOURCEORDER,@PRIORITY,0,SYSDATE(),
                @CREATOR,@CREATOR,SYSDATE(),@SKUSEQ,@TASKMODE,@ORDERINFO,@WORKNAME)",
                new List<SugarParameter>
                {
                    new SugarParameter("@ID", taskId),
                    new SugarParameter("@CODE", taskId),
                    new SugarParameter("@ENDTAXI", cmd.Target),
                    new SugarParameter("@CONTAINER", cmd.Container),
                    new SugarParameter("@STARTTAXI", cmd.LocationCode),
                    new SugarParameter("@ZONECODE", zoneCode),
                    new SugarParameter("@SOURCEORDER", sourceOrder),
                    new SugarParameter("@PRIORITY", cmd.Priority),
                    new SugarParameter("@CREATOR", taskCreator),
                    new SugarParameter("@SKUSEQ", cmd.SkuSeq),
                    new SugarParameter("@TASKMODE", cmd.TaskMode),
                    new SugarParameter("@ORDERINFO", string.IsNullOrEmpty(cmd.OrderInfo) ? (object)DBNull.Value : cmd.OrderInfo),
                    new SugarParameter("@WORKNAME", string.IsNullOrEmpty(cmd.WorkName) ? (object)DBNull.Value : cmd.WorkName)
                });

            if (cmd.ReserveNeedles)
            {
                if (!string.IsNullOrEmpty(cmd.ReplacementAbnormalContainer))
                {
                    NeedleService.ReserveReplacementContainer(
                        db, cmd.Container, cmd.ReplacementAbnormalContainer,
                        string.IsNullOrEmpty(cmd.ReserveOrderId) ? cmd.OrderId : cmd.ReserveOrderId,
                        cmd.Target, taskCreator);
                }
                else
                {
                    string reserveOrderId = !string.IsNullOrEmpty(cmd.ReserveOrderId)
                        ? cmd.ReserveOrderId
                        : (string.IsNullOrEmpty(cmd.OrderId) ? headerId : cmd.OrderId);
                    NeedleService.ReserveContainer(db, cmd.Container, reserveOrderId,
                        cmd.ReserveMachineNo, cmd.Target, cmd.ReserveFlowName);
                }
            }

            return new OutboundCreateResult { HeaderId = headerId, TaskId = taskId };
        }

        public static bool TryParseGrindSequence(string sourceOrder, out string specBeforeGrind, out int targetMc)
        {
            specBeforeGrind = string.Empty;
            targetMc = 0;
            if (string.IsNullOrWhiteSpace(sourceOrder))
            {
                return false;
            }

            sourceOrder = sourceOrder.Trim();
            Match match = Regex.Match(sourceOrder, @"\*M(\d+)$", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                targetMc = int.Parse(match.Groups[1].Value);
                if (targetMc < 1)
                {
                    return false;
                }

                specBeforeGrind = sourceOrder.Substring(0, match.Index);
                return true;
            }

            char lastChar = sourceOrder[sourceOrder.Length - 1];
            if (!char.IsDigit(lastChar))
            {
                return false;
            }

            targetMc = lastChar - '0';
            if (targetMc < 1 || targetMc > 9)
            {
                return false;
            }

            specBeforeGrind = sourceOrder.Substring(0, sourceOrder.Length - 1);
            return true;
        }

        public static int CountAvailableOutboundLocations(SqlSugarClient db, string sourceOrder)
        {
            const string sql = @"
SELECT COUNT(*)
FROM wms_base_location
WHERE SOURCEORDER = @SOURCEORDER
  AND ENABLED = 1
  AND OUTENABLED = 1
  AND CONTAINER != ''
  AND ISAVIALABLE = 0";
            object scalar = db.Ado.GetScalar(sql, new SugarParameter("@SOURCEORDER", sourceOrder));
            return scalar == null ? 0 : Convert.ToInt32(scalar);
        }

        /// <summary>
        /// 按目标磨次优先、不足则依次降级(M5→M4→…→M1)统计可用库存，不允许使用更高磨次。
        /// </summary>
        public static int CountAvailableOutboundByGrindFallback(SqlSugarClient db, string requestedSourceOrder)
        {
            requestedSourceOrder = requestedSourceOrder?.Trim() ?? string.Empty;
            int targetMc;
            if (TryParseGrindSequence(requestedSourceOrder, out _, out targetMc))
            {
                const string sql = @"
SELECT COUNT(*)
FROM wms_base_location
WHERE LEFT(SOURCEORDER, CHAR_LENGTH(@req) - 1) = LEFT(@req, CHAR_LENGTH(@req) - 1)
  AND SOURCEORDER REGEXP '[0-9]$'
  AND CAST(RIGHT(SOURCEORDER, 1) AS UNSIGNED) <= @targetMc
  AND ENABLED = 1
  AND OUTENABLED = 1
  AND CONTAINER != ''
  AND ISAVIALABLE = 0";
                object scalar = db.Ado.GetScalar(sql, new List<SugarParameter>
                {
                    new SugarParameter("@req", requestedSourceOrder),
                    new SugarParameter("@targetMc", targetMc)
                });
                return scalar == null ? 0 : Convert.ToInt32(scalar);
            }

            return CountAvailableOutboundLocations(db, requestedSourceOrder);
        }

        public static DataTable SelectAvailableOutboundLocations(SqlSugarClient db, string sourceOrder, int limit)
        {
            if (limit <= 0)
            {
                return db.Ado.GetDataTable(@"
SELECT LOCATIONCODE, CONTAINER, SOURCEORDER, TUNNELNUM
FROM wms_base_location
WHERE 1 = 0");
            }

            string sql = $@"
SELECT LOCATIONCODE, CONTAINER, SOURCEORDER, TUNNELNUM
FROM wms_base_location
WHERE SOURCEORDER = @SOURCEORDER
  AND ENABLED = 1
  AND OUTENABLED = 1
  AND CONTAINER != ''
  AND ISAVIALABLE = 0
ORDER BY LASTEDITTIME ASC, LOCATIONCODE ASC
LIMIT {limit}";
            return db.Ado.GetDataTable(sql, new SugarParameter("@SOURCEORDER", sourceOrder));
        }

        /// <summary>
        /// 按目标磨次优先、不足则依次降级(M5→M4→…→M1)选取库位，各磨次内 FIFO。
        /// </summary>
        public static DataTable SelectAvailableOutboundByGrindFallback(SqlSugarClient db, string requestedSourceOrder, int quantity)
        {
            requestedSourceOrder = requestedSourceOrder?.Trim() ?? string.Empty;
            if (quantity <= 0)
            {
                return SelectAvailableOutboundLocations(db, string.Empty, 0);
            }

            int targetMc;
            if (TryParseGrindSequence(requestedSourceOrder, out _, out targetMc))
            {
                string sql = $@"
SELECT LOCATIONCODE, CONTAINER, SOURCEORDER, TUNNELNUM
FROM wms_base_location
WHERE LEFT(SOURCEORDER, CHAR_LENGTH(@req) - 1) = LEFT(@req, CHAR_LENGTH(@req) - 1)
  AND SOURCEORDER REGEXP '[0-9]$'
  AND CAST(RIGHT(SOURCEORDER, 1) AS UNSIGNED) <= @targetMc
  AND ENABLED = 1
  AND OUTENABLED = 1
  AND CONTAINER != ''
  AND ISAVIALABLE = 0
ORDER BY CAST(RIGHT(SOURCEORDER, 1) AS UNSIGNED) DESC, LASTEDITTIME ASC, LOCATIONCODE ASC
LIMIT {quantity}";
                return db.Ado.GetDataTable(sql, new List<SugarParameter>
                {
                    new SugarParameter("@req", requestedSourceOrder),
                    new SugarParameter("@targetMc", targetMc)
                });
            }

            return SelectAvailableOutboundLocations(db, requestedSourceOrder, quantity);
        }

        /// <summary>
        /// 单针改造：按针数叫料的最佳适配选盒。
        /// 规则（2026-11-05 业务确认）：
        ///  1. 磨次优先高于一切——始终先耗尽磨次数字最高的档（与既有 M5→M1 降级口径一致）；
        ///  2. 同磨次档内最佳适配：优先"针数 ≥ 剩余需求"中针数最小的盒（多发最少）；
        ///     档内无单盒可满足时，出档内针数最大的盒继续凑，本档耗尽进入下一档；
        ///  3. 针数相同取候选序靠前者（候选已按 LASTEDITTIME 排序，即 FIFO 作次级口径）；
        ///  4. 针表无数据的历史盒按默认容量 NeedleService.TEMP_NEEDLE_COUNT 折算。
        /// 复杂度最坏 O(n²)，n=单规格候选盒数（现实几十~几百盒，纯内存比较，无数据库往返）。
        /// </summary>
        public static List<DataRow> SelectBoxesByNeedleBestFit(DataTable candidates, Dictionary<string, int> needleMap, int needleNeed)
        {
            List<DataRow> result = new List<DataRow>();
            if (candidates == null || candidates.Rows.Count == 0 || needleNeed <= 0)
            {
                return result;
            }

            int n = candidates.Rows.Count;
            int[] needles = new int[n];
            int[] grinds = new int[n];
            bool[] used = new bool[n];
            for (int i = 0; i < n; i++)
            {
                DataRow r = candidates.Rows[i];
                string ctn = r["CONTAINER"].ToString();
                int cnt;
                if (needleMap == null || !needleMap.TryGetValue(ctn, out cnt) || cnt <= 0)
                {
                    cnt = NeedleService.TEMP_NEEDLE_COUNT;
                }
                needles[i] = cnt;

                string so = r["SOURCEORDER"].ToString().Trim();
                grinds[i] = (so.Length > 0 && char.IsDigit(so[so.Length - 1])) ? so[so.Length - 1] - '0' : 0;
            }

            int need = needleNeed;
            while (need > 0)
            {
                // 当前仍有未选盒的最高磨次档
                int g = -1;
                for (int i = 0; i < n; i++)
                {
                    if (!used[i] && grinds[i] > g) g = grinds[i];
                }
                if (g < 0) break; // 候选耗尽

                int pick = -1;
                // 优先：档内针数 ≥ 剩余需求且针数最小的盒（同值取靠前者=FIFO）
                for (int i = 0; i < n; i++)
                {
                    if (used[i] || grinds[i] != g || needles[i] < need) continue;
                    if (pick < 0 || needles[i] < needles[pick]) pick = i;
                }
                // 次选：档内针数最大的盒继续凑（同值取靠前者=FIFO）
                if (pick < 0)
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (used[i] || grinds[i] != g) continue;
                        if (pick < 0 || needles[i] > needles[pick]) pick = i;
                    }
                }
                if (pick < 0) break;

                used[pick] = true;
                result.Add(candidates.Rows[pick]);
                need -= needles[pick];
            }
            return result;
        }
    }
}
