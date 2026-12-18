using System;
using System.Collections.Generic;
using System.Data;
using SqlSugar;
using TR.ORM.Model;

namespace TRXWMS.BILL.WCS
{
    /// <summary>
    /// 小钻工单状态机（主表唯一“写入入口”）。
    /// 约定：
    /// 1) 主表是工单状态的权威来源，所有状态迁移只经本类，禁止在别处散落改主表。
    /// 2) ACTIVE_FLAG='1' 表示“正在执行(ACTIVE 或 ABNORMAL)”。配合唯一索引 uk_active，
    ///    保证全局同时最多一个正在执行的工单（ABNORMAL 也占用名额）。
    /// 3) 本类不做 Begin/Commit，事务由调用方控制（与现有 DbTransactionScope / Ado.BeginTran 兼容）。
    /// </summary>
    public class SmallDrillWorkOrderStateService
    {
        public const string StatusWaiting = "WAITING";
        public const string StatusActive = "ACTIVE";
        public const string StatusCompleted = "COMPLETED";
        public const string StatusCancelled = "CANCELLED";
        public const string StatusForceClosed = "FORCECLOSED";
        public const string StatusAbnormal = "ABNORMAL";

        private const string ActiveFlagValue = "1";

        private readonly SqlSugarClient _db;

        public SmallDrillWorkOrderStateService(SqlSugarClient db)
        {
            if (db == null) throw new ArgumentNullException("db");
            _db = db;
        }

        private static string NewId()
        {
            return Guid.NewGuid().ToString("N");
        }

        private int Exec(string sql, params SugarParameter[] ps)
        {
            return _db.Ado.ExecuteCommand(sql, ps);
        }

        // ============================ 查询 ============================

        public wms_smalldrill_workorder GetByOrderId(string orderId)
        {
            if (string.IsNullOrWhiteSpace(orderId)) return null;
            return _db.Queryable<wms_smalldrill_workorder>()
                     .Where(x => x.ORDERID == orderId)
                     .First();
        }

        /// <summary>返回“正在执行”的工单（ACTIVE 或 ABNORMAL）。None 表示当前无进行中工单。</summary>
        public wms_smalldrill_workorder GetActive()
        {
            return _db.Queryable<wms_smalldrill_workorder>()
                     .Where(x => x.STATUS == StatusActive || x.STATUS == StatusAbnormal)
                     .OrderBy(x => x.ACTIVATED_TIME)
                     .First();
        }

        /// <summary>是否存在“其它正在执行工单”（排除指定工单）。</summary>
        public bool HasOtherRunning(string excludeOrderId)
        {
            excludeOrderId = (excludeOrderId ?? string.Empty).Trim();
            return _db.Queryable<wms_smalldrill_workorder>()
                     .Where(x => (x.STATUS == StatusActive || x.STATUS == StatusAbnormal)
                                 && x.ORDERID != excludeOrderId)
                     .Any();
        }

        // ============================ 下发建单 ============================

        /// <summary>
        /// 工单下发时建/更新主表行。startActive=true 且当前无其它执行中工单时直接进入 ACTIVE，
        /// 否则落 WAITING；并发下若 uk_active 冲突会自动降级为 WAITING。
        /// </summary>
        /// <returns>true 表示该工单当前处于执行中（ACTIVE/ABNORMAL）；false 表示等待。</returns>
        public bool EnsureOnDispatch(string orderId, string workname, int demandQty, bool startActive)
        {
            orderId = (orderId ?? string.Empty).Trim();
            if (orderId.Length == 0) return false;

            var exist = GetByOrderId(orderId);
            if (exist != null)
            {
                Exec(@"UPDATE wms_smalldrill_workorder
SET WORKNAME=@workname, DEMAND_QTY=@demand, LASTEDITOR='WMS', LASTEDITTIME=NOW()
WHERE ORDERID=@orderId",
                    new SugarParameter("@workname", workname),
                    new SugarParameter("@demand", demandQty),
                    new SugarParameter("@orderId", orderId));
                return IsRunningStatus(exist.STATUS);
            }

            bool reallyActive = startActive && GetActive() == null;
            if (InsertRow(orderId, workname, demandQty, reallyActive)) return reallyActive;

            // 并发下置 ACTIVE 触发 uk_active 冲突：降级为 WAITING 再插一次
            InsertRow(orderId, workname, demandQty, false);
            return false;
        }

        private static bool IsRunningStatus(string status)
        {
            return string.Equals(status, StatusActive, StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, StatusAbnormal, StringComparison.OrdinalIgnoreCase);
        }

        private bool InsertRow(string orderId, string workname, int demandQty, bool active)
        {
            string status = active ? StatusActive : StatusWaiting;
            try
            {
                Exec(@"INSERT INTO wms_smalldrill_workorder
(ID,ORDERID,WORKNAME,STATUS,CUR_SKUSEQ,DEMAND_QTY,DONE_QTY,ABNORMAL_QTY,ACTIVE_FLAG,CREATETIME,ACTIVATED_TIME,LASTEDITOR,LASTEDITTIME)
VALUES(@id,@orderId,@workname,@status,@cur,@demand,0,0,@flag,NOW(),@activated,'WMS',NOW())",
                    new SugarParameter("@id", NewId()),
                    new SugarParameter("@orderId", orderId),
                    new SugarParameter("@workname", workname),
                    new SugarParameter("@status", status),
                    new SugarParameter("@cur", active ? (object)1 : null),
                    new SugarParameter("@demand", demandQty),
                    new SugarParameter("@flag", active ? ActiveFlagValue : null),
                    new SugarParameter("@activated", active ? (object)DateTime.Now : null));
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ============================ 激活 / 状态迁移 ============================

        /// <summary>WAITING -> ACTIVE（单活由 uk_active 兜底）。成功返回 true。</summary>
        public bool TryActivate(string orderId, int skuSeq, string editor)
        {
            orderId = (orderId ?? string.Empty).Trim();
            if (orderId.Length == 0) return false;
            try
            {
                int rows = Exec(@"UPDATE wms_smalldrill_workorder
SET STATUS=@active, ACTIVE_FLAG='1', CUR_SKUSEQ=@seq,
    ACTIVATED_TIME=IFNULL(ACTIVATED_TIME,NOW()), LASTEDITOR=@ed, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId AND STATUS=@waiting",
                    new SugarParameter("@active", StatusActive),
                    new SugarParameter("@waiting", StatusWaiting),
                    new SugarParameter("@seq", skuSeq),
                    new SugarParameter("@ed", editor ?? "WMS"),
                    new SugarParameter("@orderId", orderId));
                return rows > 0;
            }
            catch
            {
                // uk_active 冲突：已存在其它执行中工单
                return false;
            }
        }

        /// <summary>激活最早的一个 WAITING 工单（排除 currentOrderId）。无其它执行中工单才成功，返回激活的工单号或 null。</summary>
        public string ActivateEarliestWaiting(string excludeOrderId, string editor)
        {
            excludeOrderId = (excludeOrderId ?? string.Empty).Trim();
            if (GetActive() != null) return null;

            var next = _db.Queryable<wms_smalldrill_workorder>()
                          .Where(x => x.STATUS == StatusWaiting && x.ORDERID != excludeOrderId)
                          .OrderBy(x => x.CREATETIME)
                          .First();
            if (next == null) return null;

            return TryActivate(next.ORDERID, 1, editor) ? next.ORDERID : null;
        }

        /// <summary>切换当前执行规格（仍为 ACTIVE）。</summary>
        public void SetCurrentSkuSeq(string orderId, int skuSeq, string editor)
        {
            Exec(@"UPDATE wms_smalldrill_workorder
SET CUR_SKUSEQ=@seq, LASTEDITOR=@ed, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId AND STATUS IN ('ACTIVE','ABNORMAL')",
                new SugarParameter("@seq", skuSeq),
                new SugarParameter("@ed", editor ?? "WMS"),
                new SugarParameter("@orderId", (orderId ?? string.Empty).Trim()));
        }

        /// <summary>ACTIVE -> ABNORMAL（有待换料异常），仍占用单活名额。</summary>
        public void MarkAbnormal(string orderId, string editor)
        {
            Exec(@"UPDATE wms_smalldrill_workorder
SET STATUS=@abnormal, ACTIVE_FLAG='1', LASTEDITOR=@ed, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId AND STATUS=@active",
                new SugarParameter("@abnormal", StatusAbnormal),
                new SugarParameter("@active", StatusActive),
                new SugarParameter("@ed", editor ?? "WMS"),
                new SugarParameter("@orderId", (orderId ?? string.Empty).Trim()));
        }

        /// <summary>ABNORMAL -> ACTIVE（换料完成恢复执行）。</summary>
        public void RestoreActive(string orderId, string editor)
        {
            Exec(@"UPDATE wms_smalldrill_workorder
SET STATUS=@active, ACTIVE_FLAG='1', LASTEDITOR=@ed, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId AND STATUS=@abnormal",
                new SugarParameter("@active", StatusActive),
                new SugarParameter("@abnormal", StatusAbnormal),
                new SugarParameter("@ed", editor ?? "WMS"),
                new SugarParameter("@orderId", (orderId ?? string.Empty).Trim()));
        }

        /// <summary>ACTIVE/ABNORMAL -> COMPLETED（释放单活名额）。</summary>
        public void Complete(string orderId, string editor)
        {
            Exec(@"UPDATE wms_smalldrill_workorder
SET STATUS=@completed, ACTIVE_FLAG=NULL, COMPLETED_TIME=NOW(), LASTEDITOR=@ed, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId AND STATUS IN ('ACTIVE','ABNORMAL')",
                new SugarParameter("@completed", StatusCompleted),
                new SugarParameter("@ed", editor ?? "WMS"),
                new SugarParameter("@orderId", (orderId ?? string.Empty).Trim()));
        }

        /// <summary>整单取消：任意未完成状态 -> CANCELLED（释放单活名额，记录时间/人/原因）。</summary>
        public void Cancel(string orderId, string editor, string reason)
        {
            Exec(@"UPDATE wms_smalldrill_workorder
SET STATUS=@cancelled, ACTIVE_FLAG=NULL, CANCELLED_TIME=NOW(),
    CANCEL_OPERATOR=@ed, CANCEL_REASON=@reason, LASTEDITOR=@ed, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId AND STATUS IN ('WAITING','ACTIVE','ABNORMAL')",
                new SugarParameter("@cancelled", StatusCancelled),
                new SugarParameter("@ed", editor ?? "WMS"),
                new SugarParameter("@reason", reason),
                new SugarParameter("@orderId", (orderId ?? string.Empty).Trim()));
        }

        /// <summary>强制结案：ACTIVE/ABNORMAL -> FORCECLOSED（释放单活名额，记录时间/人/原因）。</summary>
        public void ForceClose(string orderId, string editor, string reason)
        {
            Exec(@"UPDATE wms_smalldrill_workorder
SET STATUS=@closed, ACTIVE_FLAG=NULL, FORCECLOSE_TIME=NOW(),
    FORCECLOSE_OPERATOR=@ed, FORCECLOSE_REASON=@reason, LASTEDITOR=@ed, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId AND STATUS IN ('ACTIVE','ABNORMAL')",
                new SugarParameter("@closed", StatusForceClosed),
                new SugarParameter("@ed", editor ?? "WMS"),
                new SugarParameter("@reason", reason),
                new SugarParameter("@orderId", (orderId ?? string.Empty).Trim()));
        }

        // ============================ 进度刷新（冗余展示，不影响状态） ============================

        /// <summary>
        /// 聚合出库单头刷新 DEMAND/DONE/ABNORMAL 冗余计数。
        /// 口径：demand=非换料补配单头数；done=非补配且 STATE=3；abnormal=待换料异常(STATE=5 且非取消/强制结案)。
        /// </summary>
        public void RefreshProgress(string orderId)
        {
            orderId = (orderId ?? string.Empty).Trim();
            if (orderId.Length == 0) return;

            DataTable dt = _db.Ado.GetDataTable(@"
SELECT
  IFNULL(SUM(CASE WHEN IFNULL(REMARK,'') NOT LIKE '%换料补配%'
                       AND IFNULL(REMARK,'') NOT LIKE '%已完成出库|人工确认取消当前规格%'
                  THEN 1 ELSE 0 END),0) AS demand,
  IFNULL(SUM(CASE WHEN STATE=3 AND IFNULL(REMARK,'') NOT LIKE '%换料补配%'
                       AND IFNULL(REMARK,'') NOT LIKE '%已完成出库|人工确认取消当前规格%'
                  THEN 1 ELSE 0 END),0) AS done,
  IFNULL(SUM(CASE WHEN STATE=5 AND IFNULL(REMARK,'') NOT LIKE '%取消%'
                       AND IFNULL(REMARK,'') NOT LIKE '%强制结案%'
                       AND IFNULL(REMARK,'') NOT LIKE '%已完成出库|人工确认取消当前规格%'
                  THEN 1 ELSE 0 END),0) AS abn,
  COUNT(DISTINCT SKUSEQ) AS skuCount
FROM wms_bill_putoutheader
WHERE ORDERID=@orderId AND TARGET='1002' AND IFNULL(REMARK,'') LIKE '%组盘出库%'",
                new SugarParameter("@orderId", orderId));

            int demand = 0, done = 0, abn = 0, skuCount = 0;
            if (dt != null && dt.Rows.Count > 0)
            {
                DataRow r = dt.Rows[0];
                demand = r["demand"] == DBNull.Value ? 0 : Convert.ToInt32(r["demand"]);
                done = r["done"] == DBNull.Value ? 0 : Convert.ToInt32(r["done"]);
                abn = r["abn"] == DBNull.Value ? 0 : Convert.ToInt32(r["abn"]);
                skuCount = r["skuCount"] == DBNull.Value ? 0 : Convert.ToInt32(r["skuCount"]);
            }

            Exec(@"UPDATE wms_smalldrill_workorder
SET DEMAND_QTY=@demand, SKU_COUNT=@skuCount, DONE_QTY=@done, ABNORMAL_QTY=@abn, LASTEDITTIME=NOW()
WHERE ORDERID=@orderId",
                new SugarParameter("@demand", demand),
                new SugarParameter("@skuCount", skuCount),
                new SugarParameter("@done", done),
                new SugarParameter("@abn", abn),
                new SugarParameter("@orderId", orderId));
        }

        /// <summary>
        /// 按运行子状态自动校正 ACTIVE ↔ ABNORMAL：
        /// 有 NORMAL 在途任务 → ACTIVE；无在途任务且存在待换料异常 → ABNORMAL；否则不动（交给装盘完成/结案处理）。
        /// </summary>
        public void SyncRunningSubState(string orderId)
        {
            orderId = (orderId ?? string.Empty).Trim();
            if (orderId.Length == 0) return;

            var wo = GetByOrderId(orderId);
            if (wo == null || !IsRunningStatus(wo.STATUS)) return;

            DataTable dt = _db.Ado.GetDataTable(@"
SELECT
  (SELECT COUNT(1) FROM wms_stocker_task s
     WHERE s.TYPE=2 AND s.ENDTAXI='1002' AND s.STATE BETWEEN 0 AND 2
       AND UPPER(IFNULL(s.TASKMODE,''))='NORMAL'
       AND s.ORDERINFO LIKE CONCAT(@id,'-%')) AS pendingTask,
  (SELECT COUNT(1) FROM wms_bill_putoutheader h
     WHERE h.ORDERID=@id AND h.TARGET='1002' AND IFNULL(h.REMARK,'') LIKE '%组盘出库%'
       AND h.STATE=5
       AND IFNULL(h.REMARK,'') NOT LIKE '%换料补配%'
       AND IFNULL(h.REMARK,'') NOT LIKE '%已换料%'
       AND IFNULL(h.REMARK,'') NOT LIKE '%取消%'
       AND IFNULL(h.REMARK,'') NOT LIKE '%强制结案%'
       AND IFNULL(h.REMARK,'') NOT LIKE '%已完成出库|人工确认取消当前规格%') AS awaitSwap",
                new SugarParameter("@id", orderId));

            int pendingTask = 0, awaitSwap = 0;
            if (dt != null && dt.Rows.Count > 0)
            {
                DataRow r = dt.Rows[0];
                pendingTask = r["pendingTask"] == DBNull.Value ? 0 : Convert.ToInt32(r["pendingTask"]);
                awaitSwap = r["awaitSwap"] == DBNull.Value ? 0 : Convert.ToInt32(r["awaitSwap"]);
            }

            if (pendingTask > 0)
            {
                if (string.Equals(wo.STATUS, StatusAbnormal, StringComparison.OrdinalIgnoreCase))
                {
                    RestoreActive(orderId, "WMS");
                }
            }
            else if (awaitSwap > 0)
            {
                if (string.Equals(wo.STATUS, StatusActive, StringComparison.OrdinalIgnoreCase))
                {
                    MarkAbnormal(orderId, "WMS");
                }
            }
        }
    }
}
