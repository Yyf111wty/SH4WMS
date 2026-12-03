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
