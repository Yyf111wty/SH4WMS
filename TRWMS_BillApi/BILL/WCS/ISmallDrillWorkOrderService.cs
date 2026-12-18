using TRWMS_BillApi.Models.Response;

namespace TRXWMS.BILL.WCS
{
    public interface ISmallDrillWorkOrderService
    {
        SmallDrillWorkOrderListResult GetWorkOrders(int historyDays);

        SmallDrillWorkOrderHistoryPageResult GetHistoryWorkOrders(int page, int limit, int historyDays, string startDate = null, string endDate = null, string status = null);

        SmallDrillWorkOrderTreeNode GetHistoryWorkOrderDetails(string orderId);

        SmallDrillSpecTrayListResult GetSpecTrays(string orderId, int skuSeq);

        SmallDrillWorkOrderActionResult MarkTrayAbnormal(string orderId, int skuSeq, string container, string reason, bool forceInTransit, string editor, string ip);

        SmallDrillWorkOrderActionResult SwapTray(string orderId, int skuSeq, string abnormalContainer, string editor, string ip);

        SmallDrillWorkOrderActionResult ActivateNextSpec(string orderId, int currentSkuSeq, string editor, string ip);

        SmallDrillWorkOrderActionResult ActivateNextWorkOrder(string currentOrderId, string editor, string ip);

        SmallDrillWorkOrderActionResult CancelCurrentSpec(string orderId, int skuSeq, string reason, bool confirmWcsCompleted, string editor, string ip);

        SmallDrillWorkOrderActionResult CancelEntireOrder(string orderId, string reason, string editor, string ip);

        SmallDrillWorkOrderActionResult ForceCloseWorkOrder(string orderId, string reason, string editor, string ip);

        SmallDrillStuckOrderDiagnoseResult DiagnoseStuckOrders(bool dryRun, string editor, string ip);
    }
}
