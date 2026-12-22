using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using SqlSugar;
using TR.ORM.Model;

namespace TR.ORM
{
    // 调用方负责开启事务。
    public static class OutboundCancellationStore
    {
        private const string PutoutRoute = @"
 WHERE SOURCEORDER <=> @SOURCEORDER AND CONTAINER <=> @CONTAINER
   AND TARGET <=> @TARGET AND LOCATIONCODE <=> @LOCATIONCODE AND IFNULL(SKUSEQ, 0) = @SKUSEQ";

        private const string SmallDrillTarget = "1002";

        public static bool ClearPendingTask(SqlSugarClient db, string taskId, string editor)
        {
            var tasks = db.Ado.GetDataTable(@"
SELECT SOURCEORDER, CONTAINER, ENDTAXI, STARTTAXI, IFNULL(SKUSEQ, 0) AS SKUSEQ
  FROM wms_stocker_task WHERE ID=@ID AND TYPE=2 AND STATE=0 FOR UPDATE",
                new List<SugarParameter> { new SugarParameter("@ID", taskId) });
            if (tasks.Rows.Count != 1)
                return false;

            DataRow task = tasks.Rows[0];
            var route = RouteParameters(task["SOURCEORDER"], task["CONTAINER"], task["ENDTAXI"], task["STARTTAXI"], Convert.ToInt32(task["SKUSEQ"]));
            var headers = db.Ado.GetDataTable("SELECT ID FROM wms_bill_putoutheader" + PutoutRoute + " AND STATE=0 FOR UPDATE", route);
            if (headers.Rows.Count != 1)
                return false;

            return DeletePutout(db, headers.Rows[0]["ID"].ToString(), editor);
        }

        public static bool DeletePutout(SqlSugarClient db, string headerId, string editor)
        {
            var header = db.Queryable<wms_bill_putoutheader>().Where(h => h.ID == headerId).First();
            if (header == null)
                return false;
            if (header.STATE == 1)
                throw new InvalidOperationException("堆垛机执行中，请稍后再取消出库单。");

            if (header.STATE == 0)
                DeletePendingTasks(db, header);

            var parameters = new List<SugarParameter>
            {
                new SugarParameter("@ID", header.ID),
                new SugarParameter("@STATE", header.STATE)
            };
            db.Ado.ExecuteCommand("DELETE FROM wms_bill_putoutbody WHERE HEADERID=@ID", parameters);
            int deleted = db.Ado.ExecuteCommand("DELETE FROM wms_bill_putoutheader WHERE ID=@ID AND STATE=@STATE", parameters);
            if (deleted != 1)
                throw new InvalidOperationException("出库单状态已变化，请刷新后重试。");

            if (header.STATE == 0)
            {
                ReleaseLocation(db, header, editor);
                NeedleReservationStore.ReleaseForPutout(db, header.CONTAINER, header.ID, header.ORDERID, editor);
            }
            else if (header.STATE == 5)
            {
                ReleaseAbnormalReservation(db, header, editor);
            }

            return true;
        }

        /// <summary>
        /// 删除一条待执行（STATE=0）的重复出库任务，并把关联的出库单头 QUESTFLAG 回退为 0。
        /// 用于“同盒+同库位”重复任务清理后的取消流程：保留一条任务，其余重复任务删除了，
        /// 但头单仍要可被 WCS 再次下发，故不能只删任务而不解除头单下发标记。
        /// 删除前校验：任务必须为 STATE=0；关联的出库单头必须按路由唯一匹配且仍为 STATE=0，
        /// 防止任务与头单错配或并发领取。
        /// </summary>
        /// <returns>实际删除的任务数（0 或 1）</returns>
        public static int DeleteDuplicatePendingTask(SqlSugarClient db, string taskId, string editor)
        {
            if (db == null) throw new ArgumentNullException("db");
            editor = string.IsNullOrWhiteSpace(editor) ? "WCS" : editor.Trim();

            var taskRow = db.Ado.GetDataTable(@"
SELECT ID, TYPE, STATE, SOURCEORDER, CONTAINER, ENDTAXI, STARTTAXI, ZONECODE,
       IFNULL(SKUSEQ, 0) AS SKUSEQ, ORDERINFO
  FROM wms_stocker_task
 WHERE ID=@ID
FOR UPDATE",
                new List<SugarParameter> { new SugarParameter("@ID", taskId) });
            if (taskRow.Rows.Count != 1)
                return 0;

            DataRow t = taskRow.Rows[0];
            if (Convert.ToInt32(t["TYPE"]) != 2 || Convert.ToInt32(t["STATE"]) != 0)
                return 0; // 仅删除待执行的出库任务；执行中/已完成任务不删

            string orderInfo = t["ORDERINFO"] == DBNull.Value ? string.Empty : t["ORDERINFO"].ToString();
            string sourceOrder = t["SOURCEORDER"] == DBNull.Value ? null : t["SOURCEORDER"].ToString();
            string container = t["CONTAINER"] == DBNull.Value ? null : t["CONTAINER"].ToString();
            string endTaxi = t["ENDTAXI"] == DBNull.Value ? null : t["ENDTAXI"].ToString();
            string startTaxi = t["STARTTAXI"] == DBNull.Value ? null : t["STARTTAXI"].ToString();
            int skuSeq = Convert.ToInt32(t["SKUSEQ"]);

            var parameters = new List<SugarParameter>
            {
                new SugarParameter("@SOURCEORDER", sourceOrder ?? (object)DBNull.Value),
                new SugarParameter("@CONTAINER", container ?? (object)DBNull.Value),
                new SugarParameter("@ENDTAXI", endTaxi ?? (object)DBNull.Value),
                new SugarParameter("@LOCATIONCODE", startTaxi ?? (object)DBNull.Value),
                new SugarParameter("@TARGET", endTaxi ?? (object)DBNull.Value),
                new SugarParameter("@SKUSEQ", skuSeq),
                new SugarParameter("@ORDERINFO", string.IsNullOrWhiteSpace(orderInfo) ? (object)DBNull.Value : orderInfo)
            };

            // 小钻任务通过 ORDERINFO LIKE '订单ID-%' 关联头单 ORDERID；非小钻任务（ORDERINFO 为空）不走此清理。
            if (string.IsNullOrWhiteSpace(orderInfo))
                return 0;

            var headers = db.Ado.GetDataTable(@"
SELECT h.ID, h.STATE
  FROM wms_bill_putoutheader h
 WHERE h.SOURCEORDER = @SOURCEORDER
   AND h.CONTAINER = @CONTAINER
   AND h.LOCATIONCODE = @LOCATIONCODE
   AND h.TARGET = @TARGET
   AND IFNULL(h.SKUSEQ, 0) = @SKUSEQ
   AND h.ORDERID IS NOT NULL AND h.ORDERID <> ''
   AND @ORDERINFO LIKE CONCAT(h.ORDERID, '-%')
   AND IFNULL(h.REMARK, '') LIKE '%组盘出库%'
   AND h.STATE = 0
FOR UPDATE", parameters);
            if (headers.Rows.Count != 1)
                return 0;

            int deleted = db.Ado.ExecuteCommand("DELETE FROM wms_stocker_task WHERE ID=@ID AND STATE=0",
                new List<SugarParameter> { new SugarParameter("@ID", taskId) });
            if (deleted != 1)
                return 0;

            // 删除了重复任务后，头单若仍有其他 STATE=0 任务则可继续下发；若没有，头单就悬空。
            // 无论如何先把头单 QUESTFLAG 回退，让它可以被 A01 重新下发（若有剩余任务）；
            // 若没有剩余任务，头单将因无任务可下发而保持待选状态，不会卡住 WCS。
            db.Ado.ExecuteCommand(@"
UPDATE wms_bill_putoutheader
SET QUESTFLAG=0, QUESTTIME=NULL, LASTEDITOR=@EDITOR, LASTEDITTIME=NOW()
WHERE ID=@ID AND STATE=0 AND IFNULL(QUESTFLAG,0)=1",
                new List<SugarParameter> { new SugarParameter("@ID", headers.Rows[0]["ID"].ToString()), new SugarParameter("@EDITOR", editor) });

            return deleted;
        }

        /// <summary>
        /// 下发任务时，清理同一盒号 + 同一库位（STARTTAXI）的重复待执行出库堆垛机任务。
        /// 保留规则：有 ENDTAXI=1002 的小钻任务时，优先保留一条小钻任务；否则保留 CREATETIME 最早的一条（同创建时间取 ID 字典序）。
        /// 只删除 STATE=0 的重复任务，不删除 STATE=2 的已完成任务。
        /// </summary>
        public static int CleanDuplicatePendingTasksByBoxLocation(SqlSugarClient db, string container, string startTaxi, string keepTaskId, string editor)
        {
            if (db == null) throw new ArgumentNullException("db");
            editor = string.IsNullOrWhiteSpace(editor) ? "WCS" : editor.Trim();

            if (string.IsNullOrWhiteSpace(container) || string.IsNullOrWhiteSpace(startTaxi))
                return 0;

            var tasks = db.Ado.GetDataTable(@"
SELECT ID,TYPE,STATE,ZONECODE,ENDTAXI,ORDERINFO,SKUSEQ,SOURCEORDER,CONTAINER,STARTTAXI,CREATETIME
FROM wms_stocker_task
WHERE TYPE=2 AND STATE=0
  AND CONTAINER=@CONTAINER
  AND STARTTAXI=@STARTTAXI
  AND ID<>@KEEP_ID
FOR UPDATE",
                new List<SugarParameter>
                {
                    new SugarParameter("@CONTAINER", container),
                    new SugarParameter("@STARTTAXI", startTaxi),
                    new SugarParameter("@KEEP_ID", string.IsNullOrWhiteSpace(keepTaskId) ? (object)DBNull.Value : keepTaskId)
                });
            if (tasks == null || tasks.Rows.Count == 0)
                return 0;

            int deleted = 0;
            foreach (DataRow r in tasks.Rows)
            {
                string taskId = GetString(r, "ID");
                if (string.IsNullOrWhiteSpace(taskId)
                    || string.Equals(taskId, keepTaskId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                deleted += DeleteOneDuplicatePendingTask(db, r, editor);
            }
            return deleted;
        }

        /// <summary>
        /// 删除一条重复的待执行出库任务。
        /// 若是小钻任务（ENDTAXI=1002 且有 ORDERINFO），按出库路由精确匹配唯一头单；删除后若没有同路线剩余待执行任务，把头单 QUESTFLAG 回退为 0。
        /// 非小钻任务只删除堆垛机任务，不触碰出库单头，避免因出库单与任务无关联字段而误改 QUESTFLAG。
        /// </summary>
        private static int DeleteOneDuplicatePendingTask(SqlSugarClient db, DataRow t, string editor)
        {
            if (t == null)
                return 0;

            string id = GetString(t, "ID");
            string container = GetString(t, "CONTAINER");
            string startTaxi = GetString(t, "STARTTAXI");
            string endTaxi = GetString(t, "ENDTAXI");
            string orderInfo = GetString(t, "ORDERINFO");
            string sourceOrder = GetString(t, "SOURCEORDER");
            string zoneCode = GetString(t, "ZONECODE") ?? "101";
            int skuSeq = GetInt32(t, "SKUSEQ");

            if (string.IsNullOrWhiteSpace(id)
                || GetInt32(t, "TYPE") != 2
                || GetInt32(t, "STATE") != 0)
            {
                return 0;
            }

            bool isSmallDrill = string.Equals(endTaxi, SmallDrillTarget, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(orderInfo);
            string headerId = null;

            if (isSmallDrill)
            {
                var headerParameters = new List<SugarParameter>
                {
                    new SugarParameter("@SOURCEORDER", sourceOrder ?? (object)DBNull.Value),
                    new SugarParameter("@CONTAINER", container ?? (object)DBNull.Value),
                    new SugarParameter("@STARTTAXI", startTaxi ?? (object)DBNull.Value),
                    new SugarParameter("@TARGET", endTaxi ?? (object)DBNull.Value),
                    new SugarParameter("@ZONECODE", zoneCode),
                    new SugarParameter("@SKUSEQ", skuSeq),
                    new SugarParameter("@ORDERINFO", orderInfo)
                };
                var headers = db.Ado.GetDataTable(@"
SELECT h.ID
FROM wms_bill_putoutheader h
WHERE h.SOURCEORDER <=> @SOURCEORDER
  AND h.CONTAINER <=> @CONTAINER
  AND h.LOCATIONCODE <=> @STARTTAXI
  AND h.TARGET <=> @TARGET
  AND IFNULL(h.ZONECODE,'101') = @ZONECODE
  AND IFNULL(h.SKUSEQ, 0) = @SKUSEQ
  AND h.ORDERID IS NOT NULL AND h.ORDERID <> ''
  AND @ORDERINFO LIKE CONCAT(h.ORDERID, '-%')
  AND IFNULL(h.REMARK, '') LIKE '%组盘出库%'
  AND h.STATE = 0
FOR UPDATE", headerParameters);
                if (headers.Rows.Count != 1)
                    return 0; // 头单不唯一或不存在时不删，避免无关联字段时误删

                headerId = headers.Rows[0]["ID"].ToString();
            }

            int deleted = db.Ado.ExecuteCommand("DELETE FROM wms_stocker_task WHERE ID=@ID AND STATE=0",
                new List<SugarParameter> { new SugarParameter("@ID", id) });
            if (deleted != 1)
                return 0;

            if (isSmallDrill && headerId != null)
            {
                var remainParameters = new List<SugarParameter>
                {
                    new SugarParameter("@SOURCEORDER", sourceOrder ?? (object)DBNull.Value),
                    new SugarParameter("@CONTAINER", container ?? (object)DBNull.Value),
                    new SugarParameter("@STARTTAXI", startTaxi ?? (object)DBNull.Value),
                    new SugarParameter("@TARGET", endTaxi ?? (object)DBNull.Value),
                    new SugarParameter("@ZONECODE", zoneCode),
                    new SugarParameter("@SKUSEQ", skuSeq)
                };
                int remain = GetInt(db, @"
SELECT COUNT(1)
FROM wms_stocker_task
WHERE TYPE=2 AND STATE=0
  AND SOURCEORDER <=> @SOURCEORDER
  AND CONTAINER <=> @CONTAINER
  AND STARTTAXI <=> @STARTTAXI
  AND ENDTAXI <=> @TARGET
  AND IFNULL(ZONECODE,'101') = @ZONECODE
  AND IFNULL(SKUSEQ, 0) = @SKUSEQ", remainParameters);

                if (remain == 0)
                {
                    db.Ado.ExecuteCommand(@"
UPDATE wms_bill_putoutheader
SET QUESTFLAG=0, QUESTTIME=NULL, LASTEDITOR=@EDITOR, LASTEDITTIME=NOW()
WHERE ID=@ID AND STATE=0 AND IFNULL(QUESTFLAG,0)=1",
                        new List<SugarParameter>
                        {
                            new SugarParameter("@ID", headerId),
                            new SugarParameter("@EDITOR", editor)
                        });
                }
            }

            return deleted;
        }

        private static string GetString(DataRow row, string column)
        {
            if (row == null || row.Table.Columns.Contains(column) == false)
                return null;
            object value = row[column];
            return value == DBNull.Value ? null : value.ToString();
        }

        private static int GetInt32(DataRow row, string column)
        {
            if (row == null || row.Table.Columns.Contains(column) == false)
                return 0;
            object value = row[column];
            if (value == DBNull.Value || value == null)
                return 0;
            return Convert.ToInt32(value);
        }

        private static int GetInt(SqlSugarClient db, string sql, List<SugarParameter> parameters)
        {
            object scalar = db.Ado.GetScalar(sql, parameters);
            if (scalar == null || scalar == DBNull.Value)
                return 0;
            return Convert.ToInt32(scalar);
        }

        public static bool ReleaseLocation(SqlSugarClient db, wms_bill_putoutheader header, string editor)
        {
            if (string.IsNullOrWhiteSpace(header.LOCATIONCODE))
                return false;

            var parameters = LocationParameters(header);
            parameters.Add(new SugarParameter("@EDITOR", editor));
            return db.Ado.ExecuteCommand(@"
UPDATE wms_base_location SET OUTENABLED=1, LASTEDITOR=@EDITOR, LASTEDITTIME=SYSDATE()
 WHERE ZONECODE=@ZONECODE AND LOCATIONCODE=@LOCATIONCODE AND CONTAINER=@CONTAINER AND OUTENABLED=0", parameters) > 0;
        }

        public static int ReleaseAbnormalReservation(SqlSugarClient db, wms_bill_putoutheader header, string editor)
        {
            if (string.IsNullOrWhiteSpace(header.LOCATIONCODE) || string.IsNullOrWhiteSpace(header.CONTAINER))
                return 0;

            // 异常单可能来自已到站托盘，只有盒仍在原库位且没有在途出库单时才恢复为可用。
            var location = db.Ado.GetDataTable(@"
SELECT ID FROM wms_base_location l
 WHERE l.ZONECODE=@ZONECODE AND l.LOCATIONCODE=@LOCATIONCODE AND l.CONTAINER=@CONTAINER AND l.ISAVIALABLE=0
   AND NOT EXISTS (
       SELECT 1 FROM wms_bill_putoutheader h WHERE h.CONTAINER=@CONTAINER AND h.STATE IN (0, 1) FOR UPDATE
   )
   AND NOT EXISTS (
       SELECT 1 FROM wms_stocker_task t WHERE t.CONTAINER=@CONTAINER AND t.TYPE=2 AND t.STATE IN (0, 1) FOR UPDATE
   ) FOR UPDATE", LocationParameters(header));
            if (location.Rows.Count == 0)
                return 0;

            return NeedleReservationStore.ReleaseForPutout(db, header.CONTAINER, header.ID, header.ORDERID, editor);
        }

        private static void DeletePendingTasks(SqlSugarClient db, wms_bill_putoutheader header)
        {
            var route = RouteParameters(header.SOURCEORDER, header.CONTAINER, header.TARGET, header.LOCATIONCODE, header.SKUSEQ);
            var tasks = db.Ado.GetDataTable(@"
SELECT ID, STATE FROM wms_stocker_task
 WHERE TYPE=2 AND STATE IN (0, 1) AND SOURCEORDER <=> @SOURCEORDER AND CONTAINER <=> @CONTAINER
   AND ENDTAXI <=> @TARGET AND STARTTAXI <=> @LOCATIONCODE AND IFNULL(SKUSEQ, 0) = @SKUSEQ
 ORDER BY ID FOR UPDATE", route);
            if (tasks.Rows.Count == 0)
                return;
            if (tasks.Rows.Cast<DataRow>().Any(task => Convert.ToInt32(task["STATE"]) == 1))
                throw new InvalidOperationException("堆垛机执行中，请稍后再取消出库单。");

            var headers = db.Ado.GetDataTable("SELECT ID FROM wms_bill_putoutheader" + PutoutRoute
                + " AND STATE IN (0, 1) FOR UPDATE", route);
            if (headers.Rows.Count != 1 || headers.Rows[0]["ID"].ToString() != header.ID)
                throw new InvalidOperationException("出库任务关联的单据已变化或不唯一，请核对后重试。");

            foreach (DataRow task in tasks.Rows)
            {
                int deleted = db.Ado.ExecuteCommand("DELETE FROM wms_stocker_task WHERE ID=@ID AND STATE=0",
                    new List<SugarParameter> { new SugarParameter("@ID", task["ID"]) });
                if (deleted != 1)
                    throw new InvalidOperationException("出库任务状态已变化，请刷新后重试。");
            }
        }

        private static List<SugarParameter> RouteParameters(object sourceOrder, object container, object target, object location, int skuSeq)
        {
            return new List<SugarParameter>
            {
                new SugarParameter("@SOURCEORDER", sourceOrder ?? DBNull.Value),
                new SugarParameter("@CONTAINER", container ?? DBNull.Value),
                new SugarParameter("@TARGET", target ?? DBNull.Value),
                new SugarParameter("@LOCATIONCODE", location ?? DBNull.Value),
                new SugarParameter("@SKUSEQ", skuSeq)
            };
        }

        private static List<SugarParameter> LocationParameters(wms_bill_putoutheader header)
        {
            return new List<SugarParameter>
            {
                new SugarParameter("@ZONECODE", string.IsNullOrWhiteSpace(header.ZONECODE) ? "101" : header.ZONECODE.Trim()),
                new SugarParameter("@LOCATIONCODE", header.LOCATIONCODE.Trim()),
                new SugarParameter("@CONTAINER", (header.CONTAINER ?? string.Empty).Trim())
            };
        }
    }
}
