using System;
using System.Collections.Generic;
using SqlSugar;

namespace TR.ORM
{
    public static class NeedleReservationStore
    {
        public static int ReleaseForPutout(SqlSugarClient db, string container, string headerId, string orderId, string editor)
        {
            // 小钻按工单预占，SAP 叫料按出库单头预占。
            string reserveOrder = string.IsNullOrWhiteSpace(orderId) ? headerId : orderId;
            return UnreserveContainer(db, container?.Trim(), reserveOrder?.Trim(), editor, matchReserveOrder: true);
        }

        // 与取消出库共用调用方的事务，保证履历与库存一起提交。
        public static int UnreserveContainer(SqlSugarClient db, string container, string sourceOrder, string editor,
                                             bool matchReserveOrder)
        {
            if (matchReserveOrder && (string.IsNullOrWhiteSpace(container) || string.IsNullOrWhiteSpace(sourceOrder)))
                return 0;

            var parameters = new List<SugarParameter>
            {
                new SugarParameter("@ctn", container),
                new SugarParameter("@cr", editor)
            };
            string reserveOrderFilter = string.Empty;
            if (matchReserveOrder)
            {
                parameters.Add(new SugarParameter("@reserveOrder", sourceOrder));
                reserveOrderFilter = " AND RESERVEORDER=@reserveOrder";
            }

            var historyParameters = new List<SugarParameter>(parameters)
            {
                new SugarParameter("@biz", "UNRESERVE"),
                new SugarParameter("@so", sourceOrder),
                new SugarParameter("@to", "AVAILABLE"),
                new SugarParameter("@fs", "RESERVED")
            };
            int recorded = db.Ado.ExecuteCommand(@"
INSERT INTO wms_needle_transaction
      (ID, NEEDLEID, NEEDLENO, BIZTYPE, SOURCEORDER, FROMSTATUS, TOSTATUS,
       FROMITEMCODE, TOITEMCODE, FROMCONTAINER, TOCONTAINER, FROMPOSITION, TOPOSITION,
       INBOUNDSOURCE, OUTMACHINENO, OUTTARGET, REMARK, CREATOR, CREATETIME)
SELECT UUID(), ID, NEEDLENO, @biz, @so, STATUS, @to,
       ITEMCODE, ITEMCODE, CONTAINER, CONTAINER, POSITIONCODE, POSITIONCODE,
       INBOUNDSOURCE, OUTMACHINENO, NULL, '', @cr, sysdate()
  FROM wms_needle_inventory
 WHERE CONTAINER=@ctn AND STATUS=@fs" + reserveOrderFilter, historyParameters);
            if (recorded == 0)
                return 0;

            int updated = db.Ado.ExecuteCommand(@"
UPDATE wms_needle_inventory SET STATUS='AVAILABLE', RESERVEORDER=NULL, LASTEDITOR=@cr, LASTEDITTIME=sysdate()
 WHERE CONTAINER=@ctn AND STATUS='RESERVED'" + reserveOrderFilter, parameters);
            if (matchReserveOrder && updated != recorded)
                throw new InvalidOperationException("取消单针预占失败：库存更新数量与履历数量不一致。");

            return recorded;
        }
    }
}
