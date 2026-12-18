using System;
using SqlSugar;

namespace TR.ORM.Model
{
    /// <summary>
    /// 小钻工单主表：工单生命周期权威（状态 / 单活 / 取消结案时间）。
    /// 状态：WAITING / ACTIVE / COMPLETED / CANCELLED / FORCECLOSED / ABNORMAL。
    /// ACTIVE_FLAG：正在执行(ACTIVE 或 ABNORMAL)时置 '1'，其它为 NULL；配合唯一索引实现全局单活。
    /// </summary>
    public partial class wms_smalldrill_workorder
    {
        public wms_smalldrill_workorder() { }

        [SugarColumn(IsPrimaryKey = true)]
        public string ID { get; set; }

        public string ORDERID { get; set; }

        public string WORKNAME { get; set; }

        public string STATUS { get; set; }

        public int? CUR_SKUSEQ { get; set; }

        public int DEMAND_QTY { get; set; }

        public int SKU_COUNT { get; set; }

        public int DONE_QTY { get; set; }

        public int ABNORMAL_QTY { get; set; }

        public string ACTIVE_FLAG { get; set; }

        public DateTime CREATETIME { get; set; }

        public DateTime? ACTIVATED_TIME { get; set; }

        public DateTime? COMPLETED_TIME { get; set; }

        public DateTime? CANCELLED_TIME { get; set; }

        public string CANCEL_OPERATOR { get; set; }

        public string CANCEL_REASON { get; set; }

        public DateTime? FORCECLOSE_TIME { get; set; }

        public string FORCECLOSE_OPERATOR { get; set; }

        public string FORCECLOSE_REASON { get; set; }

        public string LASTEDITOR { get; set; }

        public DateTime? LASTEDITTIME { get; set; }
    }
}
