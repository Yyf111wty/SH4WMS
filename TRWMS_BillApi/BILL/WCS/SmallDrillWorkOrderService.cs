using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using SqlSugar;
using TR.ORM;
using TR.ORM.Model;
using TR.Service;
using TRWMS_BillApi.Models.Response;
using TRXWMS.BILL.DAL;
using TRXWMS.BILL.LOG;
using TRXWMS.BILL.PrepareMachine;

namespace TRXWMS.BILL.WCS
{
    /// <summary>
    /// 小钻出库工单调度：单盒异常、换料补配、开启下一规格/工单。
    /// </summary>
    public class SmallDrillWorkOrderService : ISmallDrillWorkOrderService
    {
        private const string SmallDrillRemark = "组盘出库";
        private const string SmallDrillTarget = "1002";
        private const string ReplacementTag = "换料补配";
        private const string AbnormalTag = "异常";
        private const string ReplacedContainerTag = "原盒:";
        private const string RootContainerTag = "根盒:";
        private const string WcsCompletedPackingExcludedTag = "已完成出库|人工确认取消当前规格";

        private readonly DbContext _db = new DbContext();
        private readonly wms_bill_putoutheaderService _putoutHeaderService = new wms_bill_putoutheaderService();
        private readonly wms_bill_putoutbodyService _putoutBodyService = new wms_bill_putoutbodyService();
        private readonly wms_stocker_taskService _taskService = new wms_stocker_taskService();

        // 同一个请求内只加载一次，避免重复全量取数（明细接口原来会各取两遍）
        private List<wms_bill_putoutheader> _headersCacheAll;
        private List<wms_stocker_task> _tasksCacheAll;
        private DateTime? _tasksCacheFrom;
        private List<wms_stocker_task> _tasksCacheWindow;

        // 只读接口的请求级快照：把原来「每个工单/规格查一次库」改成内存匹配（原来是 180+ 条 SQL）
        private Dictionary<string, List<wms_bill_putoutheader>> _snapshotByOrder;
        private Dictionary<string, List<wms_bill_putoutheader>> _stateRowsByOrder;
        private List<wms_stocker_task> _snapshotPendingPrefetch;
        private List<SmallDrillWorkOrderTreeNode> _builtGroupCache;

        public SmallDrillWorkOrderListResult GetWorkOrders(int historyDays)
        {
            var runningOrders = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => x.STATUS == SmallDrillWorkOrderStateService.StatusActive
                    || x.STATUS == SmallDrillWorkOrderStateService.StatusAbnormal
                    || x.STATUS == SmallDrillWorkOrderStateService.StatusWaiting)
                .OrderBy(x => x.CREATETIME)
                .ToList();
            var orderIds = runningOrders
                .Select(x => (x.ORDERID ?? string.Empty).Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var headers = orderIds.Count == 0
                ? new List<wms_bill_putoutheader>()
                : _putoutHeaderService.Query(h => orderIds.Contains(h.ORDERID)
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget).ToList();
            var tasks = orderIds.Count == 0
                ? new List<wms_stocker_task>()
                : _taskService.Query(t => t.TYPE == 2
                    && t.ENDTAXI == SmallDrillTarget
                    && t.ORDERINFO != null
                    && t.ORDERINFO != "").ToList()
                    .Where(t => orderIds.Any(id => t.ORDERINFO.StartsWith(id + "-", StringComparison.Ordinal)))
                    .ToList();

            PrepareReadSnapshot(headers);
            var orderGroups = headers
                .GroupBy(h => h.ORDERID.Trim())
                .Select(g => BuildWorkOrderNode(g.Key, g.ToList(), tasks))
                .OrderBy(n => n.CreateTime)
                .ToList();
            ApplyWorkOrderStatusFromMainTable(orderGroups);

            string currentOrderId = ResolveCurrentOrderId(orderGroups, tasks);
            int currentSkuSeq = ResolveCurrentSkuSeq(currentOrderId, headers, tasks);
            SmallDrillWorkOrderTreeNode currentNode = null;

            foreach (var node in orderGroups)
            {
                bool isCurrentOrder = OrderIdEquals(node.OrderId, currentOrderId);
                bool readOnly = node.QueueStatus == "completed" || node.QueueStatus == "abnormal" || node.QueueStatus == "waiting";
                int executingSkuSeq = ResolveCurrentSkuSeq(node.OrderId, headers, tasks);
                int advanceFromSkuSeq = ResolveAdvanceFromSkuSeq(node.OrderId, headers, tasks);
                node.ReadOnly = readOnly;
                bool canActivateNextOrder = isCurrentOrder && ResolveCanActivateNextOrder(node.OrderId, orderGroups);
                node.CanActivateNextOrder = canActivateNextOrder;
                node.CanCancelEntireOrder = (node.QueueStatus == "active" || node.QueueStatus == "waiting") && node.PendingTrays > 0;
                var orderHeadersForNode = headers.Where(h => OrderIdEquals(h.ORDERID, node.OrderId)).ToList();
                node.CanForceCloseWorkOrder = node.QueueStatus == "active" && node.PendingTrays == 0 && HasAbnormalAwaitingSwap(orderHeadersForNode);

                if (node.Children != null)
                {
                    foreach (var spec in node.Children)
                    {
                        spec.ReadOnly = readOnly;
                        spec.IsCurrentExecutingSpec = node.QueueStatus == "active" && executingSkuSeq > 0 && spec.SkuSeq == executingSkuSeq;
                        spec.CanActivateNextSpec = node.QueueStatus == "active"
                            && spec.SkuSeq == advanceFromSkuSeq
                            && !HasBlockingWork(node.OrderId, spec.SkuSeq)
                            && HasActivatableNextSpec(node.OrderId, spec.SkuSeq);
                        spec.CanCancelCurrentSpec = node.QueueStatus == "active" && spec.IsCurrentExecutingSpec && spec.PendingTrays > 0;
                        spec.CanActivateNextOrder = canActivateNextOrder && spec.IsCurrentExecutingSpec;
                    }
                }
                if (isCurrentOrder) currentNode = node;
            }

            var activeList = orderGroups.Where(n => n.QueueStatus == "active").OrderBy(n => n.CreateTime).ToList();
            var waitingList = orderGroups.Where(n => n.QueueStatus == "waiting").OrderBy(n => n.CreateTime).ToList();
            bool canNext = ResolveCanActivateNextOrder(currentOrderId, orderGroups);

            return new SmallDrillWorkOrderListResult
            {
                CurrentOrderId = currentOrderId,
                CurrentSkuSeq = currentSkuSeq,
                CanActivateNextOrder = canNext,
                ActivateNextOrderBlockReason = canNext ? string.Empty : ExplainCanActivateNextOrderBlock(currentOrderId, orderGroups),
                Active = activeList,
                Waiting = waitingList,
                History = new List<SmallDrillWorkOrderTreeNode>()
            };
        }

        public SmallDrillWorkOrderHistoryPageResult GetHistoryWorkOrders(int page, int limit, int historyDays, string startDate = null, string endDate = null, string status = null)
        {
            page = Math.Max(1, page);
            limit = Math.Max(1, Math.Min(limit, 100));
            historyDays = historyDays <= 0 ? 30 : Math.Min(historyDays, 3650);

            DateTime? from = null;
            DateTime? to = null;
            DateTime parsed;
            if (!string.IsNullOrWhiteSpace(startDate) && DateTime.TryParse(startDate.Trim(), out parsed))
                from = parsed.Date;
            if (!string.IsNullOrWhiteSpace(endDate) && DateTime.TryParse(endDate.Trim(), out parsed))
                to = parsed.Date.AddDays(1).AddSeconds(-1);
            // 未指定日期范围时，回退为“最近 historyDays 天”
            if (!from.HasValue && !to.HasValue)
                from = DateTime.Now.AddDays(-historyDays);

            var query = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => x.STATUS == SmallDrillWorkOrderStateService.StatusCompleted
                    || x.STATUS == SmallDrillWorkOrderStateService.StatusCancelled
                    || x.STATUS == SmallDrillWorkOrderStateService.StatusForceClosed);
            if (from.HasValue)
            {
                DateTime fromValue = from.Value;
                query = query.Where(x => x.CREATETIME >= fromValue);
            }
            if (to.HasValue)
            {
                DateTime toValue = to.Value;
                query = query.Where(x => x.CREATETIME <= toValue);
            }
            if (!string.IsNullOrWhiteSpace(status))
            {
                string statusValue = status.Trim().ToUpperInvariant();
                query = query.Where(x => x.STATUS == statusValue);
            }

            int count = query.Count();
            var data = query.OrderBy(x => x.CREATETIME, OrderByType.Desc)
                .ToPageList(page, limit)
                .Select(ToHistoryNode)
                .ToList();

            return new SmallDrillWorkOrderHistoryPageResult
            {
                Page = page,
                Limit = limit,
                Count = count,
                Data = data
            };
        }

        public SmallDrillWorkOrderTreeNode GetHistoryWorkOrderDetails(string orderId)
        {
            orderId = (orderId ?? string.Empty).Trim();
            if (orderId.Length == 0) return null;

            var wo = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => x.ORDERID == orderId
                    && (x.STATUS == SmallDrillWorkOrderStateService.StatusCompleted
                        || x.STATUS == SmallDrillWorkOrderStateService.StatusCancelled
                        || x.STATUS == SmallDrillWorkOrderStateService.StatusForceClosed))
                .First();
            if (wo == null) return null;

            var headers = QuerySmallDrillHeaders(orderId: orderId);
            var tasks = _taskService.Query(t => t.TYPE == 2 && t.ENDTAXI == SmallDrillTarget
                    && t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-"))
                .ToList();
            var node = BuildWorkOrderNode(orderId, headers, tasks);
            ApplyWorkOrderStatusFromMainTable(new List<SmallDrillWorkOrderTreeNode> { node });
            node.ReadOnly = true;
            node.Children?.ForEach(x => x.ReadOnly = true);
            return node;
        }

        private static SmallDrillWorkOrderTreeNode ToHistoryNode(wms_smalldrill_workorder order)
        {
            string status = (order.STATUS ?? string.Empty).ToUpperInvariant();
            string text = status == SmallDrillWorkOrderStateService.StatusCompleted ? "已完成"
                : status == SmallDrillWorkOrderStateService.StatusCancelled ? "整单取消"
                : status == SmallDrillWorkOrderStateService.StatusForceClosed ? "强制结案"
                : status;
            return new SmallDrillWorkOrderTreeNode
            {
                NodeId = order.ORDERID,
                OrderId = order.ORDERID,
                Workname = order.WORKNAME,
                QueueStatus = status == SmallDrillWorkOrderStateService.StatusCompleted ? "completed" : "abnormal",
                QueueStatusText = text,
                CreateTime = order.CREATETIME,
                DemandQty = order.DEMAND_QTY,
                DoneTrays = order.DONE_QTY,
                AbnormalTrays = order.ABNORMAL_QTY,
                SkuCount = order.SKU_COUNT,
                LastEditTime = order.LASTEDITTIME,
                ReadOnly = true,
                Children = new List<SmallDrillWorkOrderTreeNode>()
            };
        }

        public SmallDrillSpecTrayListResult GetSpecTrays(string orderId, int skuSeq)
        {
            orderId = (orderId ?? string.Empty).Trim();
            var headers = _putoutHeaderService
                .Query(h =>
                    h.ORDERID == orderId
                    && h.SKUSEQ == skuSeq
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget)
                .OrderBy(h => h.CREATETIME)
                .ToList();

            var tasks = QuerySmallDrillTasks()
                .Where(t => t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-", StringComparison.Ordinal) && t.SKUSEQ == skuSeq)
                .ToList();

            string workname = tasks.Select(t => t.WORKNAME).FirstOrDefault(w => !string.IsNullOrWhiteSpace(w)) ?? orderId;
            string spec = headers.Select(h => h.SOURCEORDER).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty;
            int demandQty = GetDemandQty(headers);
            int activeQty = GetActiveQty(headers);

            var allHeaders = QuerySmallDrillHeaders();
            var allTasks = QuerySmallDrillTasks();
            var orderHeaders = allHeaders
                .Where(h => string.Equals((h.ORDERID ?? string.Empty).Trim(), orderId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var orderTasks = allTasks
                .Where(t => t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-", StringComparison.Ordinal))
                .ToList();

            var woNode = BuildWorkOrderNode(orderId, orderHeaders, orderTasks);
            int executingSkuSeq = ResolveCurrentSkuSeq(orderId, allHeaders, allTasks);
            bool specAwaitingSwap = headers.Any(IsAbnormalAwaitingSwapHeader);
            bool isCurrentSpec = woNode.QueueStatus == "active"
                && skuSeq > 0
                && ((executingSkuSeq > 0 && skuSeq == executingSkuSeq) || specAwaitingSwap);
            bool readOnly = woNode.QueueStatus != "active" || !isCurrentSpec;

            var swappedContainers = new HashSet<string>(
                headers
                    .Where(h => IsReplacementRemark(h.REMARK))
                    .Select(h => ParseReplacedContainer(h.REMARK))
                    .Where(c => !string.IsNullOrWhiteSpace(c)),
                StringComparer.OrdinalIgnoreCase);

            var trayItems = headers.Select(h =>
            {
                var trayType = IsReplacementRemark(h.REMARK) ? "换料补配" : "正常";
                bool alreadySwappedOut = swappedContainers.Contains(h.CONTAINER ?? string.Empty);
                return new SmallDrillSpecTrayItem
                {
                    HeaderId = h.ID,
                    Container = h.CONTAINER,
                    Spec = h.SOURCEORDER,
                    State = h.STATE,
                    StateText = MapStateText(h.STATE),
                    TrayType = trayType,
                    ReplacedContainer = ParseReplacedContainer(h.REMARK),
                    RootContainer = ParseRootContainer(h.REMARK, h.CONTAINER),
                    LocationCode = h.LOCATIONCODE,
                    Remark = h.REMARK,
                    CreateTime = h.CREATETIME,
                    QuestFlag = h.QUESTFLAG,
                    LastEditTime = h.LASTEDITTIME,
                    ReadOnly = readOnly,
                    CanMarkAbnormal = !readOnly && h.STATE >= 0 && h.STATE <= 2,
                    AlreadySwappedOut = alreadySwappedOut,
                    CanSwap = !readOnly && h.STATE == 5 && !alreadySwappedOut
                };
            }).ToList();

            return new SmallDrillSpecTrayListResult
            {
                OrderId = orderId,
                Workname = workname,
                SkuSeq = skuSeq,
                Spec = spec,
                DemandQty = demandQty,
                ActiveQty = activeQty,
                IsCurrentExecutingSpec = isCurrentSpec,
                ReadOnly = readOnly,
                Trays = trayItems
            };
        }

        public SmallDrillWorkOrderActionResult MarkTrayAbnormal(string orderId, int skuSeq, string container, string reason, bool forceInTransit, string editor, string ip)
        {
            var result = new SmallDrillWorkOrderActionResult();
            orderId = (orderId ?? string.Empty).Trim();
            container = (container ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(orderId) || string.IsNullOrEmpty(container))
            {
                result.Message = "orderId与container不能为空";
                return result;
            }

            editor = string.IsNullOrWhiteSpace(editor) ? "工单调度" : editor.Trim();
            reason = string.IsNullOrWhiteSpace(reason) ? "现场无法继续装盘" : reason.Trim();

            try
            {
                if (!EnsureCurrentExecutingSpec(orderId, skuSeq, out string specError))
                {
                    result.Message = specError;
                    return result;
                }

                var header = _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && h.SKUSEQ == skuSeq
                    && h.CONTAINER == container
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget).FirstOrDefault();

                if (header == null)
                {
                    result.Message = "未找到对应托盘出库单";
                    return result;
                }

                if (header.STATE == 3)
                {
                    result.Message = "已装盘的托盘不能标记异常";
                    return result;
                }

                if (header.STATE == 5)
                {
                    result.Message = "该托盘已是异常状态";
                    return result;
                }

                // 强制异常是异常兜底：允许对“已下发WCS / 已出库(STATE=2)”的托盘标记异常并补料。
                // 唯一保留的物理保护是“堆垛机执行中(STATE=1)”，需显式强制(forceInTransit)方放行（任务一并置异常）。
                if (header.STATE == 1 && !forceInTransit)
                {
                    result.Message = "该托盘堆垛机执行中，如确需强制异常请选择强制模式（任务将被置异常）";
                    return result;
                }

                if (header.STATE != 0 && header.STATE != 1 && header.STATE != 2)
                {
                    result.Message = "当前状态不允许标记异常";
                    return result;
                }

                int released = 0;
                int releasedNeedles = 0;
                int taskAffected;
                using (var transaction = DbTransactionScope.Begin())
                {
                    taskAffected = CancelTray(header, orderId, reason, editor, forceInTransit, ref released, ref releasedNeedles);
                    transaction.Commit();
                }

                RefreshAndSyncWorkOrderState(orderId);

                result.AffectedCount = 1 + taskAffected;
                result.Success = true;
                result.ReleasedLocations = released;
                if (taskAffected <= 0)
                {
                    result.Message = string.Format(
                        "托盘 {0} 出库单已标记异常，但未更新到堆垛机任务（CONTAINER={0}, SKUSEQ={1}）。",
                        container,
                        skuSeq);
                }
                else
                {
                    result.Message = string.Format("托盘 {0} 已标记异常（出库单 1 条，任务 {1} 条）。", container, taskAffected);
                }
                if (releasedNeedles > 0)
                    result.Message += string.Format("已解除单针预占 {0} 支。", releasedNeedles);
                LOGService.WriteOperateLogT(result.Message, "小钻工单-单盒异常", ip ?? string.Empty);
            }
            catch (Exception ex)
            {
                result.Message = "标记异常失败：" + ex.Message;
                LOGService.WriteOperateLogF(ex.ToString(), "小钻工单-单盒异常", ip ?? string.Empty);
            }

            return result;
        }

        private int CancelTray(wms_bill_putoutheader header, string orderId, string reason, string editor, bool forceInTransit,
                               ref int releasedLocations, ref int releasedNeedles)
        {
            int taskAffected = MarkTasksAbnormalForTray(orderId, header.SKUSEQ, header.CONTAINER, editor, forceInTransit);
            UpdateAbnormalHeader(header, AbnormalTag + ":" + reason, editor);

            var db = _db.Db;
            if (header.STATE == 0)
            {
                if (OutboundCancellationStore.ReleaseLocation(db, header, editor))
                    releasedLocations++;
                releasedNeedles += NeedleReservationStore.ReleaseForPutout(db, header.CONTAINER, header.ID, header.ORDERID, editor);
            }
            else
            {
                releasedNeedles += OutboundCancellationStore.ReleaseAbnormalReservation(db, header, editor);
            }

            return taskAffected;
        }

        private void UpdateAbnormalHeader(wms_bill_putoutheader header, string tag, string editor)
        {
            string remark = AppendRemarkTag(header.REMARK, tag);
            DateTime now = DateTime.Now;
            int updated = _db.Db.Updateable<wms_bill_putoutheader>()
                .SetColumns(h => new wms_bill_putoutheader
                {
                    STATE = 5,
                    REMARK = remark,
                    LASTEDITOR = editor,
                    LASTEDITTIME = now
                })
                .Where(h => h.ID == header.ID && h.STATE == header.STATE && h.REMARK == header.REMARK)
                .ExecuteCommand();
            if (updated != 1)
                throw new InvalidOperationException("出库记录状态已变化，请刷新工单后重试。");
        }

        private int MarkTasksAbnormalForTray(string orderId, int skuSeq, string container, string editor, bool forceInTransit)
        {
            orderId = (orderId ?? string.Empty).Trim();
            container = (container ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(container))
            {
                return 0;
            }

            string orderPrefix = orderId + "-";
            var parameters = new List<SugarParameter>
            {
                new SugarParameter("@EDITOR", editor),
                new SugarParameter("@ENDTAXI", SmallDrillTarget),
                new SugarParameter("@CONTAINER", container),
                new SugarParameter("@SKUSEQ", skuSeq),
                new SugarParameter("@ORDERPREFIX", orderPrefix + "%")
            };

            var db = _db.Db;
            // 锁住本盒可能被更新的任务，防止检查后被堆垛机领取。
            var tasks = db.Ado.GetDataTable(@"
SELECT STATE FROM wms_stocker_task
WHERE TYPE = 2 AND ENDTAXI = @ENDTAXI AND CONTAINER = @CONTAINER
  AND SKUSEQ = @SKUSEQ AND STATE BETWEEN 0 AND 2
FOR UPDATE", parameters);
            if (!forceInTransit && tasks.Rows.Cast<DataRow>().Any(row => Convert.ToInt32(row["STATE"]) == 1))
                throw new InvalidOperationException("存在堆垛机执行中的托盘，请稍后再取消。");

            string updateSql = @"
UPDATE wms_stocker_task
SET STATE = 5,
    LASTEDITOR = @EDITOR,
    LASTEDITTIME = SYSDATE(),
    TASKMODE = CASE WHEN UPPER(IFNULL(TASKMODE, '')) = 'NORMAL' THEN 'PRE_FETCH' ELSE TASKMODE END
WHERE TYPE = 2
  AND ENDTAXI = @ENDTAXI
  AND CONTAINER = @CONTAINER
  AND SKUSEQ = @SKUSEQ
  AND STATE >= 0
  AND STATE <= 2
  AND ORDERINFO IS NOT NULL
  AND ORDERINFO LIKE @ORDERPREFIX";

            int affected = db.Ado.ExecuteCommand(updateSql, parameters);
            if (affected > 0)
            {
                return affected;
            }

            // 兜底：部分历史数据 ORDERINFO 格式不一致，按容器+规格序号匹配小钻出库任务
            return db.Ado.ExecuteCommand(@"
UPDATE wms_stocker_task
SET STATE = 5,
    LASTEDITOR = @EDITOR,
    LASTEDITTIME = SYSDATE(),
    TASKMODE = CASE WHEN UPPER(IFNULL(TASKMODE, '')) = 'NORMAL' THEN 'PRE_FETCH' ELSE TASKMODE END
WHERE TYPE = 2
  AND ENDTAXI = @ENDTAXI
  AND CONTAINER = @CONTAINER
  AND SKUSEQ = @SKUSEQ
  AND STATE >= 0
  AND STATE <= 2",
                parameters);
        }

        public SmallDrillWorkOrderActionResult SwapTray(string orderId, int skuSeq, string abnormalContainer, string editor, string ip)
        {
            var result = new SmallDrillWorkOrderActionResult();
            orderId = (orderId ?? string.Empty).Trim();
            abnormalContainer = (abnormalContainer ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(orderId) || string.IsNullOrEmpty(abnormalContainer))
            {
                result.Message = "orderId与abnormalContainer不能为空";
                return result;
            }

            editor = string.IsNullOrWhiteSpace(editor) ? "工单调度" : editor.Trim();

            try
            {
                if (!EnsureCurrentExecutingSpec(orderId, skuSeq, out string specError))
                {
                    result.Message = specError;
                    return result;
                }

                var abnormalHeader = _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && h.SKUSEQ == skuSeq
                    && h.CONTAINER == abnormalContainer
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget).FirstOrDefault();

                if (abnormalHeader == null)
                {
                    result.Message = "未找到对应托盘";
                    return result;
                }

                if (abnormalHeader.STATE != 5)
                {
                    result.Message = "仅已标记异常的托盘可换料；STATE=2 请先标记异常";
                    return result;
                }

                if (HasReplacementForContainer(orderId, skuSeq, abnormalContainer))
                {
                    result.Message = string.Format("盒 {0} 已换过料，同一盒仅允许换料一次", abnormalContainer);
                    return result;
                }

                var specHeaders = _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && h.SKUSEQ == skuSeq
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget).ToList();

                int demandQty = GetDemandQty(specHeaders);
                if (!CanSwapWithinDemand(specHeaders, demandQty))
                {
                    result.Message = string.Format(
                        "当前规格已完成/在途数已达需求上限（需求 {0}），请先处理其它在途托盘",
                        demandQty);
                    return result;
                }

                string requestedSku = abnormalHeader.SOURCEORDER;
                DataTable pick = SelectAvailableOutboundByGrindFallback(requestedSku, 1);
                if (pick == null || pick.Rows.Count == 0)
                {
                    result.Message = "库存不足，无法补配新托盘";
                    return result;
                }

                string location = pick.Rows[0]["LOCATIONCODE"].ToString();
                string newContainer = pick.Rows[0]["CONTAINER"].ToString();
                string actualSourceOrder = pick.Rows[0]["SOURCEORDER"]?.ToString()?.Trim() ?? requestedSku;

                if (specHeaders.Any(h => h.CONTAINER == newContainer && h.STATE != 5))
                {
                    result.Message = "补配托盘已在当前规格任务中，请稍后重试";
                    return result;
                }

                var refTask = _taskService.Query(t =>
                    t.TYPE == 2
                    && t.ENDTAXI == SmallDrillTarget
                    && t.CONTAINER == abnormalContainer
                    && t.ORDERINFO != null
                    && t.ORDERINFO.StartsWith(orderId + "-")
                    && t.SKUSEQ == skuSeq).FirstOrDefault();

                string workname = refTask?.WORKNAME ?? orderId;
                string orderInfo = refTask?.ORDERINFO;
                if (string.IsNullOrWhiteSpace(orderInfo))
                {
                    var sibling = _taskService.Query(t =>
                        t.TYPE == 2
                        && t.ENDTAXI == SmallDrillTarget
                        && t.ORDERINFO != null
                        && t.ORDERINFO.StartsWith(orderId + "-")
                        && t.SKUSEQ == skuSeq).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.ORDERINFO));
                    orderInfo = sibling?.ORDERINFO;
                }
                if (string.IsNullOrWhiteSpace(orderInfo))
                {
                    orderInfo = orderId + "-" + actualSourceOrder + "-1-" + skuSeq;
                }

                using (var transaction = DbTransactionScope.Begin())
                {
                    var db = _db.Db;
                    UpdateAbnormalHeader(abnormalHeader, "已换料", editor);

                    int claimed = db.Ado.ExecuteCommand(@"
UPDATE wms_base_location SET OUTENABLED=0
 WHERE LOCATIONCODE=@LOCATION AND CONTAINER=@CONTAINER AND OUTENABLED=1 AND ISAVIALABLE=0",
                        new List<SugarParameter>
                        {
                            new SugarParameter("@LOCATION", location),
                            new SugarParameter("@CONTAINER", newContainer)
                        });
                    if (claimed != 1)
                        throw new InvalidOperationException("补配托盘的库位状态已变化，请刷新后重试。");

                    NeedleService.ReserveReplacementContainer(db, newContainer, abnormalContainer, orderId, SmallDrillTarget, editor);

                    string headerId = Guid.NewGuid().ToString("D");
                    string headerRemark = BuildReplacementRemark(abnormalHeader, abnormalContainer);

                    db.Ado.ExecuteCommand(@"
INSERT INTO wms_bill_putoutheader (ID,ZONECODE,SOURCEORDER,CONTAINER,CONTAINERTYPE,QUESTFLAG,STATE,TARGET,LOCATIONCODE,ENABLED,REMARK,CREATOR,CREATETIME,SKUSEQ,ORDERID)
VALUES(@ID,'101',@SOURCEORDER,@CONTAINER,'0',0,0,'1002',@LOCATION,1,@REMARK,@CREATOR,SYSDATE(),@SKUSEQ,@ORDERID)",
                        new List<SugarParameter>
                        {
                            new SugarParameter("@ID", headerId),
                            new SugarParameter("@SOURCEORDER", actualSourceOrder),
                            new SugarParameter("@CONTAINER", newContainer),
                            new SugarParameter("@LOCATION", location),
                            new SugarParameter("@REMARK", headerRemark),
                            new SugarParameter("@CREATOR", editor),
                            new SugarParameter("@SKUSEQ", skuSeq),
                            new SugarParameter("@ORDERID", orderId)
                        });

                    db.Ado.ExecuteCommand(@"
INSERT INTO wms_bill_putoutbody (ID,HEADERID,ITEMCODE,LOT,TASK_NO_SN,CREATOR,CREATETIME)
VALUES(@ID,@HEADERID,@ITEMCODE,'','',@CREATOR,SYSDATE())",
                        new List<SugarParameter>
                        {
                            new SugarParameter("@ID", Guid.NewGuid().ToString("D")),
                            new SugarParameter("@HEADERID", headerId),
                            new SugarParameter("@ITEMCODE", actualSourceOrder),
                            new SugarParameter("@CREATOR", editor)
                        });

                    string taskId = Guid.NewGuid().ToString("D");
                    db.Ado.ExecuteCommand(@"
INSERT INTO wms_stocker_task (ID,CODE,ENDTAXI,CONTAINER,STARTTAXI,TYPE,STARTTIME,ZONECODE,SOURCEORDER,PRIORITY,STATE,CREATETIME,CREATOR,LASTEDITOR,LASTEDITTIME,SKUSEQ,TASKMODE,ORDERINFO,WORKNAME)
VALUES(@ID,@CODE,'1002',@CONTAINER,@START,2,SYSDATE(),'101',@SOURCEORDER,2,0,SYSDATE(),@CREATOR,@CREATOR,SYSDATE(),@SKUSEQ,'NORMAL',@ORDERINFO,@WORKNAME)",
                        new List<SugarParameter>
                        {
                            new SugarParameter("@ID", taskId),
                            new SugarParameter("@CODE", taskId),
                            new SugarParameter("@CONTAINER", newContainer),
                            new SugarParameter("@START", location),
                            new SugarParameter("@SOURCEORDER", actualSourceOrder),
                            new SugarParameter("@CREATOR", editor),
                            new SugarParameter("@SKUSEQ", skuSeq),
                            new SugarParameter("@ORDERINFO", orderInfo),
                            new SugarParameter("@WORKNAME", workname)
                        });

                    OutboundCancellationStore.ReleaseAbnormalReservation(db, abnormalHeader, editor);
                    transaction.Commit();
                }

                new SmallDrillWorkOrderStateService(_db.Db).RefreshProgress(orderId);

                result.Success = true;
                result.NewContainer = newContainer;
                result.AffectedCount = 1;
                result.Message = string.Format("换料成功：原盒 {0} → 新盒 {1}（{2}）", abnormalContainer, newContainer, actualSourceOrder);

                NotifyPrepareMachineQrCodeUpdate(
                    abnormalContainer,
                    newContainer,
                    actualSourceOrder,
                    editor,
                    result);

                LOGService.WriteOperateLogT(result.Message, "小钻工单-换料补配", ip ?? string.Empty);
            }
            catch (Exception ex)
            {
                result.Message = "换料失败：" + ex.Message;
                LOGService.WriteOperateLogF(ex.ToString(), "小钻工单-换料补配", ip ?? string.Empty);
            }

            return result;
        }

        public SmallDrillWorkOrderActionResult ActivateNextSpec(string orderId, int currentSkuSeq, string editor, string ip)
        {
            var result = new SmallDrillWorkOrderActionResult();
            orderId = (orderId ?? string.Empty).Trim();
            editor = string.IsNullOrWhiteSpace(editor) ? "工单调度" : editor.Trim();

            try
            {
                if (HasBlockingWork(orderId, currentSkuSeq))
                {
                    result.Message = "当前规格仍有未完成且未标记异常的托盘，请先处理";
                    return result;
                }

                int nextSkuSeq = currentSkuSeq + 1;
                if (!HasSpec(orderId, nextSkuSeq))
                {
                    result.Message = "当前工单没有下一规格";
                    return result;
                }

                if (!HasActivatableNextSpec(orderId, currentSkuSeq))
                {
                    result.Message = string.Format(
                        "工单 {0} 的 SKUSEQ={1} 已全部取消或异常，无法开启下一规格；请使用顶部「开启下一工单」处理排队工单",
                        orderId,
                        nextSkuSeq);
                    return result;
                }

                new SmallDrillWorkOrderStateService(_db.Db).SetCurrentSkuSeq(orderId, nextSkuSeq, editor);
                int activated = ActivatePendingTasksToNormal(orderId, nextSkuSeq, editor);
                if (activated == 0)
                {
                    result.Message = string.Format(
                        "工单 {0} 存在 SKUSEQ={1}，但未找到可激活的 PRE_FETCH 任务，请检查 ORDERINFO 与任务状态",
                        orderId,
                        nextSkuSeq);
                    return result;
                }

                result.Success = true;
                result.NextSkuSeq = nextSkuSeq;
                result.AffectedCount = activated;
                result.Message = string.Format("已开启工单 {0} 的下一规格 SKUSEQ={1}（激活 {2} 条任务）", orderId, nextSkuSeq, activated);
                LOGService.WriteOperateLogT(result.Message, "小钻工单-开启下一规格", ip ?? string.Empty);
            }
            catch (Exception ex)
            {
                result.Message = "开启下一规格失败：" + ex.Message;
                LOGService.WriteOperateLogF(ex.ToString(), "小钻工单-开启下一规格", ip ?? string.Empty);
            }

            return result;
        }

        public SmallDrillWorkOrderActionResult ActivateNextWorkOrder(string currentOrderId, string editor, string ip)
        {
            var result = new SmallDrillWorkOrderActionResult();
            currentOrderId = (currentOrderId ?? string.Empty).Trim();
            editor = string.IsNullOrWhiteSpace(editor) ? "工单调度" : editor.Trim();

            try
            {
                var orderGroups = BuildWorkOrderGroupList(7);
                if (!ResolveCanActivateNextOrder(currentOrderId, orderGroups))
                {
                    if (!string.IsNullOrEmpty(currentOrderId) && HasBlockingWork(currentOrderId, null))
                    {
                        result.Message = string.Format("当前工单 {0} 仍有未完成且未标记异常的托盘，请先处理", currentOrderId);
                    }
                    else if (HasOtherExecutingWorkOrder(currentOrderId, orderGroups))
                    {
                        string blockingOrderId = FindOtherExecutingWorkOrderId(currentOrderId, orderGroups);
                        result.Message = string.Format("已有其他工单 {0} 处于执行中，无法重复开启", blockingOrderId ?? currentOrderId);
                    }
                    else
                    {
                        result.Message = "等待队列中没有可开启的下一工单";
                    }

                    return result;
                }

                string nextOrderId = FindNextPendingOrderId(currentOrderId);
                if (string.IsNullOrWhiteSpace(nextOrderId))
                {
                    nextOrderId = FindNextWaitingOrderIdFromQueue(currentOrderId, orderGroups)?.OrderId;
                }

                if (string.IsNullOrWhiteSpace(nextOrderId))
                {
                    result.Message = "等待队列中没有可开启的下一工单";
                    return result;
                }

                var stateSvc = new SmallDrillWorkOrderStateService(_db.Db);
                var activeWo = stateSvc.GetActive();
                if (activeWo != null && !OrderIdEquals(activeWo.ORDERID, nextOrderId))
                {
                    result.Message = string.Format("工单 {0} 正在进行中，请先整单取消或完成后再开启下一工单", activeWo.ORDERID);
                    return result;
                }
                if (stateSvc.GetByOrderId(nextOrderId) != null)
                {
                    if (!stateSvc.TryActivate(nextOrderId, 1, editor))
                    {
                        result.Message = "已有其它工单正在进行中，无法重复开启";
                        return result;
                    }
                }
                else
                {
                    stateSvc.EnsureOnDispatch(nextOrderId, nextOrderId, 0, true);
                }

                int activated = ActivatePendingTasksToNormal(nextOrderId, 1, editor);
                if (activated == 0)
                {
                    result.Message = string.Format(
                        "已定位下一工单 {0}，但未找到可激活的 PRE_FETCH 任务，请检查 ORDERINFO 与任务状态",
                        nextOrderId);
                    return result;
                }

                result.Success = true;
                result.NextOrderId = nextOrderId;
                result.AffectedCount = activated;
                result.Message = string.Format("已开启下一工单：{0}（激活 {1} 条任务）", nextOrderId, activated);
                LOGService.WriteOperateLogT(result.Message, "小钻工单-开启下一工单", ip ?? string.Empty);
            }
            catch (Exception ex)
            {
                result.Message = "开启下一工单失败：" + ex.Message;
                LOGService.WriteOperateLogF(ex.ToString(), "小钻工单-开启下一工单", ip ?? string.Empty);
            }

            return result;
        }

        public SmallDrillWorkOrderActionResult ForceCloseWorkOrder(string orderId, string reason, string editor, string ip)
        {
            var result = new SmallDrillWorkOrderActionResult();
            orderId = (orderId ?? string.Empty).Trim();
            editor = string.IsNullOrWhiteSpace(editor) ? "工单调度" : editor.Trim();
            reason = string.IsNullOrWhiteSpace(reason) ? "强制结案(无库存无法换料)" : reason.Trim();

            try
            {
                var allHeaders = QuerySmallDrillHeaders();
                var allTasks = QuerySmallDrillTasks();
                var orderHeaders = allHeaders
                    .Where(h => OrderIdEquals(h.ORDERID, orderId))
                    .ToList();
                if (orderHeaders.Count == 0)
                {
                    result.Message = "工单不存在";
                    return result;
                }

                var orderTasks = allTasks
                    .Where(t => t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-", StringComparison.Ordinal))
                    .ToList();
                var woNode = BuildWorkOrderNode(orderId, orderHeaders, orderTasks);
                if (woNode.QueueStatus != "active")
                {
                    result.Message = "仅进行中的工单可强制结案";
                    return result;
                }

                if (woNode.PendingTrays > 0)
                {
                    result.Message = "仍有待处理托盘，请先完成出库或整单取消";
                    return result;
                }

                if (!HasAbnormalAwaitingSwap(orderHeaders))
                {
                    result.Message = "当前工单没有待换料的异常托盘，无需强制结案";
                    return result;
                }

                if (orderHeaders.Any(h => h.STATE == 1))
                {
                    result.Message = "存在堆垛机执行中的托盘，请稍后再操作";
                    return result;
                }

                var awaitingSwapHeaders = orderHeaders.Where(IsAbnormalAwaitingSwapHeader).ToList();
                int headerAffected = 0;
                int taskAffected = 0;
                using (var transaction = DbTransactionScope.Begin())
                {
                    var db = _db.Db;
                    foreach (var header in awaitingSwapHeaders.OrderBy(h => h.ID))
                    {
                        taskAffected += MarkTasksAbnormalForTray(orderId, header.SKUSEQ, header.CONTAINER, editor, false);
                        UpdateAbnormalHeader(header, AbnormalTag + ":" + reason, editor);
                        OutboundCancellationStore.ReleaseAbnormalReservation(db, header, editor);
                        headerAffected++;
                    }
                    transaction.Commit();
                }

                // 主表权威：强制结案，记录时间/操作人/原因并释放单活名额
                new SmallDrillWorkOrderStateService(_db.Db).ForceClose(orderId, editor, reason);

                result.Success = true;
                result.AffectedCount = headerAffected;
                result.Message = string.Format(
                    "工单 {0} 已强制结案：处理待换料异常 {1} 个托盘，更新任务 {2} 条",
                    orderId,
                    headerAffected,
                    taskAffected);
                LOGService.WriteOperateLogT(result.Message, "小钻工单-强制结案", ip ?? string.Empty);
            }
            catch (Exception ex)
            {
                result.Message = "强制结案失败：" + ex.Message;
                LOGService.WriteOperateLogF(ex.ToString(), "小钻工单-强制结案", ip ?? string.Empty);
            }

            return result;
        }

        public SmallDrillWorkOrderActionResult CancelCurrentSpec(string orderId, int skuSeq, string reason, bool confirmWcsCompleted, string editor, string ip)
        {
            var result = new SmallDrillWorkOrderActionResult();
            orderId = (orderId ?? string.Empty).Trim();
            editor = string.IsNullOrWhiteSpace(editor) ? "工单调度" : editor.Trim();
            reason = string.IsNullOrWhiteSpace(reason) ? "取消当前规格" : reason.Trim();

            try
            {
                if (!EnsureCurrentExecutingSpec(orderId, skuSeq, out string specError))
                {
                    result.Message = specError;
                    return result;
                }

                result = MarkPendingTraysAbnormal(orderId, skuSeq, reason, confirmWcsCompleted, editor, ip, "小钻工单-取消当前规格");
            }
            catch (Exception ex)
            {
                result.Message = "取消当前规格失败：" + ex.Message;
                LOGService.WriteOperateLogF(ex.ToString(), "小钻工单-取消当前规格", ip ?? string.Empty);
            }

            return result;
        }

        public SmallDrillWorkOrderActionResult CancelEntireOrder(string orderId, string reason, string editor, string ip)
        {
            var result = new SmallDrillWorkOrderActionResult();
            orderId = (orderId ?? string.Empty).Trim();
            editor = string.IsNullOrWhiteSpace(editor) ? "工单调度" : editor.Trim();
            reason = string.IsNullOrWhiteSpace(reason) ? "整单取消" : reason.Trim();

            try
            {
                var allHeaders = QuerySmallDrillHeaders();
                var allTasks = QuerySmallDrillTasks();
                var orderHeaders = allHeaders
                    .Where(h => OrderIdEquals(h.ORDERID, orderId))
                    .ToList();
                if (orderHeaders.Count == 0)
                {
                    result.Message = "工单不存在";
                    return result;
                }

                var orderTasks = allTasks
                    .Where(t => t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-", StringComparison.Ordinal))
                    .ToList();
                var woNode = BuildWorkOrderNode(orderId, orderHeaders, orderTasks);
                if (woNode.QueueStatus != "active" && woNode.QueueStatus != "waiting")
                {
                    result.Message = "仅进行中或等待中的工单可整单取消";
                    return result;
                }

                if (!orderHeaders.Any(h => h.STATE >= 0 && h.STATE <= 2))
                {
                    result.Message = "当前工单没有可取消的未完成托盘";
                    return result;
                }

                // 整单取消只允许所有单头均为“未下发（STATE=0 + QUESTFLAG=0，且关联任务 STATE=0）”时执行。
                // STATE=1 在途、STATE=2 已到站/WCS已完成、QUESTFLAG=1 已下发，均阻止整单取消。
                var blockedHeaders = new List<string>();
                var cancelableHeaders = new List<wms_bill_putoutheader>();
                foreach (var header in orderHeaders.OrderBy(h => h.ID))
                {
                    var taskRows = _db.Db.Ado.GetDataTable(@"
SELECT ID, STATE
FROM wms_stocker_task
WHERE TYPE=2 AND ENDTAXI=@TARGET AND CONTAINER=@CONTAINER
  AND SOURCEORDER=@SOURCEORDER AND SKUSEQ=@SKUSEQ
  AND ORDERINFO LIKE @ORDERPREFIX", new List<SugarParameter>
                    {
                        new SugarParameter("@TARGET", SmallDrillTarget),
                        new SugarParameter("@CONTAINER", header.CONTAINER),
                        new SugarParameter("@SOURCEORDER", header.SOURCEORDER),
                        new SugarParameter("@SKUSEQ", header.SKUSEQ),
                        new SugarParameter("@ORDERPREFIX", orderId + "-%")
                    });

                    bool taskOk = taskRows != null && taskRows.Rows.Count == 1
                        && Convert.ToInt32(taskRows.Rows[0]["STATE"]) == 0;

                    if (header.STATE == 0 && header.QUESTFLAG == 0 && taskOk)
                    {
                        cancelableHeaders.Add(header);
                    }
                    else
                    {
                        blockedHeaders.Add(header.CONTAINER + "(STATE=" + header.STATE
                            + ", QUESTFLAG=" + header.QUESTFLAG + ")");
                    }
                }

                if (cancelableHeaders.Count == 0)
                {
                    result.Message = "整单取消失败：没有可取消的未下发托盘。"
                        + (blockedHeaders.Count > 0 ? " 阻止的托盘：" + string.Join(",", blockedHeaders) : string.Empty);
                    return result;
                }

                int headerAffected = 0;
                int taskAffected = 0;
                int released = 0;
                int releasedNeedles = 0;
                using (var transaction = DbTransactionScope.Begin())
                {
                    var db = _db.Db;
                    foreach (var header in cancelableHeaders.OrderBy(h => h.ID))
                    {
                        var pendingTasks = db.Ado.GetDataTable(@"
SELECT ID, STATE
FROM wms_stocker_task
WHERE TYPE=2 AND ENDTAXI=@ENDTAXI AND CONTAINER=@CONTAINER
  AND SOURCEORDER=@SOURCEORDER AND SKUSEQ=@SKUSEQ
  AND ORDERINFO LIKE @ORDERPREFIX
FOR UPDATE", new List<SugarParameter>
                        {
                            new SugarParameter("@ENDTAXI", SmallDrillTarget),
                            new SugarParameter("@CONTAINER", header.CONTAINER),
                            new SugarParameter("@SOURCEORDER", header.SOURCEORDER),
                            new SugarParameter("@SKUSEQ", header.SKUSEQ),
                            new SugarParameter("@ORDERPREFIX", orderId + "-%")
                        });

                        if (pendingTasks == null || pendingTasks.Rows.Count != 1)
                            throw new InvalidOperationException("托盘 " + header.CONTAINER + " 关联堆垛机任务缺失或不唯一");
                        if (Convert.ToInt32(pendingTasks.Rows[0]["STATE"]) != 0)
                            throw new InvalidOperationException("托盘 " + header.CONTAINER + " 关联任务已下发或状态已变化");

                        var lockedHeader = db.Ado.GetDataTable(@"
SELECT ID
FROM wms_bill_putoutheader
WHERE ID=@ID AND ORDERID=@ORDERID AND SKUSEQ=@SKUSEQ
  AND TARGET='1002' AND STATE=0 AND IFNULL(QUESTFLAG,0)=0
FOR UPDATE", new List<SugarParameter>
                        {
                            new SugarParameter("@ID", header.ID),
                            new SugarParameter("@ORDERID", orderId),
                            new SugarParameter("@SKUSEQ", header.SKUSEQ)
                        });
                        if (lockedHeader == null || lockedHeader.Rows.Count != 1)
                            throw new InvalidOperationException("托盘 " + header.CONTAINER + " 出库单已下发 WCS 或状态已变化");

                        int updatedTasks = db.Ado.ExecuteCommand(@"
UPDATE wms_stocker_task
SET STATE=5,
    LASTEDITOR=@EDITOR,
    LASTEDITTIME=NOW(),
    TASKMODE=CASE WHEN UPPER(IFNULL(TASKMODE,''))='NORMAL' THEN 'PRE_FETCH' ELSE TASKMODE END
WHERE ID=@TASKID AND TYPE=2 AND ENDTAXI=@ENDTAXI AND CONTAINER=@CONTAINER
  AND SOURCEORDER=@SOURCEORDER AND SKUSEQ=@SKUSEQ
  AND ORDERINFO LIKE @ORDERPREFIX AND STATE=0", new List<SugarParameter>
                        {
                            new SugarParameter("@EDITOR", editor),
                            new SugarParameter("@TASKID", pendingTasks.Rows[0]["ID"]),
                            new SugarParameter("@ENDTAXI", SmallDrillTarget),
                            new SugarParameter("@CONTAINER", header.CONTAINER),
                            new SugarParameter("@SOURCEORDER", header.SOURCEORDER),
                            new SugarParameter("@SKUSEQ", header.SKUSEQ),
                            new SugarParameter("@ORDERPREFIX", orderId + "-%")
                        });
                        if (updatedTasks != pendingTasks.Rows.Count)
                            throw new InvalidOperationException("托盘 " + header.CONTAINER + " 堆垛机任务已被 WCS 领取，请刷新后重试");

                        string remark = AppendRemarkTag(header.REMARK, AbnormalTag + ":整单取消:" + reason);
                        int updatedHeader = db.Ado.ExecuteCommand(@"
UPDATE wms_bill_putoutheader
SET STATE=5, REMARK=@REMARK, LASTEDITOR=@EDITOR, LASTEDITTIME=NOW()
WHERE ID=@ID AND ORDERID=@ORDERID AND SKUSEQ=@SKUSEQ
  AND TARGET='1002' AND STATE=0 AND IFNULL(QUESTFLAG,0)=0", new List<SugarParameter>
                        {
                            new SugarParameter("@REMARK", remark),
                            new SugarParameter("@EDITOR", editor),
                            new SugarParameter("@ID", header.ID),
                            new SugarParameter("@ORDERID", orderId),
                            new SugarParameter("@SKUSEQ", header.SKUSEQ)
                        });
                        if (updatedHeader != 1)
                            throw new InvalidOperationException("托盘 " + header.CONTAINER + " 出库单已下发 WCS 或状态已变化");

                        if (!OutboundCancellationStore.ReleaseLocation(db, header, editor))
                            throw new InvalidOperationException("托盘 " + header.CONTAINER + " 原库位出库占用未能释放");
                        int releasedForHeader = NeedleReservationStore.ReleaseForPutout(
                            db, header.CONTAINER, header.ID, header.ORDERID, editor);

                        headerAffected++;
                        taskAffected += updatedTasks;
                        released++;
                        releasedNeedles += releasedForHeader;
                    }

                    transaction.Commit();
                }

                if (blockedHeaders.Count > 0)
                {
                    result.Success = false;
                    result.Message = "整单取消未完全执行：有未下发托盘已取消，但以下托盘因已下发或在途未被取消，请先处理后再操作："
                        + string.Join(",", blockedHeaders)
                        + "。部分已取消的托盘资源已释放，工单仍保持进行中。";
                    LOGService.WriteOperateLogT(result.Message, "小钻工单-整单取消（部分）", ip ?? string.Empty);
                    return result;
                }

                // 主表权威：整单取消，记录时间/操作人/原因并释放单活名额
                new SmallDrillWorkOrderStateService(_db.Db).Cancel(orderId, editor, reason);

                result.Success = true;
                result.AffectedCount = headerAffected;
                result.ReleasedLocations = released;
                result.Message = string.Format(
                    "工单 {0} 已整单取消：标记异常 {1} 个托盘，更新任务 {2} 条，释放库位 {3} 个，解除单针预占 {4} 支",
                    orderId,
                    headerAffected,
                    taskAffected,
                    released,
                    releasedNeedles);
                LOGService.WriteOperateLogT(result.Message, "小钻工单-整单取消", ip ?? string.Empty);
            }
            catch (Exception ex)
            {
                result.Message = "整单取消失败：" + ex.Message;
                LOGService.WriteOperateLogF(ex.ToString(), "小钻工单-整单取消", ip ?? string.Empty);
            }

            return result;
        }

        private SmallDrillWorkOrderActionResult MarkPendingTraysAbnormal(string orderId, int skuSeq, string reason, bool confirmWcsCompleted, string editor, string ip, string logTitle)
        {
            var result = new SmallDrillWorkOrderActionResult();
            var specHeaders = _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && h.SKUSEQ == skuSeq
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget
                    && (h.STATE == 0 || h.STATE == 1 || h.STATE == 2))
                .OrderBy(h => h.ID)
                .ToList();

            var wcsCompletedHeaders = new List<wms_bill_putoutheader>();
            var inProgressContainers = new List<string>();
            var inconsistentContainers = new List<string>();
            foreach (var candidate in specHeaders)
            {
                var taskRows = _db.Db.Ado.GetDataTable(@"
SELECT ID, STATE
FROM wms_stocker_task
WHERE TYPE=2 AND ENDTAXI=@TARGET AND CONTAINER=@CONTAINER
  AND SOURCEORDER=@SOURCEORDER AND SKUSEQ=@SKUSEQ
  AND ORDERINFO LIKE @ORDERPREFIX
ORDER BY CREATETIME DESC", new List<SugarParameter>
                {
                    new SugarParameter("@TARGET", SmallDrillTarget),
                    new SugarParameter("@CONTAINER", candidate.CONTAINER),
                    new SugarParameter("@SOURCEORDER", candidate.SOURCEORDER),
                    new SugarParameter("@SKUSEQ", skuSeq),
                    new SugarParameter("@ORDERPREFIX", orderId + "-%")
                });
                if (taskRows == null || taskRows.Rows.Count != 1)
                {
                    if (candidate.STATE == 0 || candidate.STATE == 1 || candidate.STATE == 2)
                        inconsistentContainers.Add(candidate.CONTAINER + "(任务缺失或不唯一)");
                    continue;
                }

                int taskState = Convert.ToInt32(taskRows.Rows[0]["STATE"]);
                if (IsWcsCompletedPackingExcluded(candidate.REMARK))
                    continue;
                if (candidate.STATE == 2 && candidate.QUESTFLAG == 1 && taskState == 2)
                {
                    wcsCompletedHeaders.Add(candidate);
                }
                else if (candidate.STATE == 1 || taskState == 1
                    || candidate.QUESTFLAG == 1 && (candidate.STATE != 2 || taskState != 2)
                    || candidate.STATE == 2)
                {
                    inProgressContainers.Add(candidate.CONTAINER);
                }
            }

            result.CancelableNotDispatchedCount = specHeaders.Count(h => h.STATE == 0 && h.QUESTFLAG == 0);
            result.WcsCompletedCount = wcsCompletedHeaders.Count;
            result.WcsInProgressCount = inProgressContainers.Count;
            result.WcsCompletedContainers = wcsCompletedHeaders.Select(h => h.CONTAINER).ToList();
            int confirmedExcluded = 0;
            if (inProgressContainers.Count > 0 || inconsistentContainers.Count > 0)
            {
                result.Success = false;
                result.Message = "当前规格存在 WCS 在途或单据/任务状态不一致的托盘，不能取消或推进。"
                    + (inProgressContainers.Count > 0 ? "在途：" + string.Join(",", inProgressContainers.Distinct()) + "。" : string.Empty)
                    + (inconsistentContainers.Count > 0 ? "异常：" + string.Join(",", inconsistentContainers.Distinct()) + "。" : string.Empty);
                return result;
            }
            if (wcsCompletedHeaders.Count > 0 && !confirmWcsCompleted)
            {
                result.RequiresConfirmation = true;
                result.Success = false;
                result.Message = "发现已下发 WCS 且已完成出库的盒子。请确认这些在途盒子已经处理完成；确认后会从当前规格组盘需求中排除。盒子不会恢复库存或库位。";
                return result;
            }

            if (confirmWcsCompleted)
            {
                foreach (var completedHeader in wcsCompletedHeaders)
                {
                    using (var transaction = DbTransactionScope.Begin())
                    {
                        var db = _db.Db;
                        var lockedTask = db.Ado.GetDataTable(@"
SELECT ID
FROM wms_stocker_task
WHERE TYPE=2 AND ENDTAXI=@TARGET AND CONTAINER=@CONTAINER
  AND SOURCEORDER=@SOURCEORDER AND SKUSEQ=@SKUSEQ AND STATE=2
  AND ORDERINFO LIKE @ORDERPREFIX
FOR UPDATE", new List<SugarParameter>
                        {
                            new SugarParameter("@TARGET", SmallDrillTarget),
                            new SugarParameter("@CONTAINER", completedHeader.CONTAINER),
                            new SugarParameter("@SOURCEORDER", completedHeader.SOURCEORDER),
                            new SugarParameter("@SKUSEQ", skuSeq),
                            new SugarParameter("@ORDERPREFIX", orderId + "-%")
                        });
                        if (lockedTask == null || lockedTask.Rows.Count != 1)
                            throw new InvalidOperationException("已完成 WCS 任务状态变化或不唯一，请刷新后重试");

                        string completedRemark = AppendRemarkTag(completedHeader.REMARK, WcsCompletedPackingExcludedTag + ":" + editor + ":" + reason);
                        int marked = db.Ado.ExecuteCommand(@"
UPDATE wms_bill_putoutheader
SET REMARK=@REMARK, LASTEDITOR=@EDITOR, LASTEDITTIME=NOW()
WHERE ID=@ID AND ORDERID=@ORDERID AND SKUSEQ=@SKUSEQ AND TARGET='1002'
  AND STATE=2 AND QUESTFLAG=1 AND IFNULL(REMARK,'') NOT LIKE CONCAT('%',@EXCLUDED,'%')", new List<SugarParameter>
                        {
                            new SugarParameter("@REMARK", completedRemark),
                            new SugarParameter("@EDITOR", editor),
                            new SugarParameter("@ID", completedHeader.ID),
                            new SugarParameter("@ORDERID", orderId),
                            new SugarParameter("@SKUSEQ", skuSeq),
                            new SugarParameter("@EXCLUDED", WcsCompletedPackingExcludedTag)
                        });
                        if (marked != 1)
                            throw new InvalidOperationException("已完成 WCS 出库单状态变化或已被确认处理，请刷新后重试");

                        transaction.Commit();
                        confirmedExcluded++;
                    }
                }
            }

            var headers = _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && h.SKUSEQ == skuSeq
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget
                    && h.STATE == 0
                    && (h.QUESTFLAG == 0 || h.QUESTFLAG == null))
                .OrderBy(h => h.ID)
                .ToList();

            if (headers.Count == 0 && wcsCompletedHeaders.Count == 0)
            {
                result.Message = "当前规格没有可取消的未下发托盘或可确认排除的 WCS 已完成托盘";
                return result;
            }

            int headerAffected = 0;
            int taskAffected = 0;
            int released = 0;
            int releasedNeedles = 0;
            int skipped = 0;
            var skipReasons = new List<string>();

            foreach (var header in headers)
            {
                try
                {
                    using (var transaction = DbTransactionScope.Begin())
                    {
                        var db = _db.Db;
                        var pendingTasks = db.Ado.GetDataTable(@"
SELECT ID, STATE
FROM wms_stocker_task
WHERE TYPE=2 AND ENDTAXI=@ENDTAXI AND CONTAINER=@CONTAINER
  AND SOURCEORDER=@SOURCEORDER AND SKUSEQ=@SKUSEQ
  AND ORDERINFO LIKE @ORDERPREFIX
FOR UPDATE", new List<SugarParameter>
                        {
                            new SugarParameter("@ENDTAXI", SmallDrillTarget),
                            new SugarParameter("@CONTAINER", header.CONTAINER),
                            new SugarParameter("@SOURCEORDER", header.SOURCEORDER),
                            new SugarParameter("@SKUSEQ", skuSeq),
                            new SugarParameter("@ORDERPREFIX", orderId + "-%")
                        });

                        if (pendingTasks == null || pendingTasks.Rows.Count != 1)
                            throw new InvalidOperationException("关联堆垛机任务缺失或不唯一");
                        if (Convert.ToInt32(pendingTasks.Rows[0]["STATE"]) != 0)
                            throw new InvalidOperationException("关联任务已下发或状态已变化");

                        var lockedHeader = db.Ado.GetDataTable(@"
SELECT ID
FROM wms_bill_putoutheader
WHERE ID=@ID AND ORDERID=@ORDERID AND SKUSEQ=@SKUSEQ
  AND TARGET='1002' AND STATE=0 AND IFNULL(QUESTFLAG,0)=0
FOR UPDATE", new List<SugarParameter>
                        {
                            new SugarParameter("@ID", header.ID),
                            new SugarParameter("@ORDERID", orderId),
                            new SugarParameter("@SKUSEQ", skuSeq)
                        });
                        if (lockedHeader == null || lockedHeader.Rows.Count != 1)
                            throw new InvalidOperationException("出库单已下发 WCS 或状态已变化");

                        int updatedTasks = db.Ado.ExecuteCommand(@"
UPDATE wms_stocker_task
SET STATE=5,
    LASTEDITOR=@EDITOR,
    LASTEDITTIME=NOW(),
    TASKMODE=CASE WHEN UPPER(IFNULL(TASKMODE,''))='NORMAL' THEN 'PRE_FETCH' ELSE TASKMODE END
WHERE ID=@TASKID AND TYPE=2 AND ENDTAXI=@ENDTAXI AND CONTAINER=@CONTAINER
  AND SOURCEORDER=@SOURCEORDER AND SKUSEQ=@SKUSEQ
  AND ORDERINFO LIKE @ORDERPREFIX AND STATE=0", new List<SugarParameter>
                        {
                            new SugarParameter("@EDITOR", editor),
                            new SugarParameter("@TASKID", pendingTasks.Rows[0]["ID"]),
                            new SugarParameter("@ENDTAXI", SmallDrillTarget),
                            new SugarParameter("@CONTAINER", header.CONTAINER),
                            new SugarParameter("@SOURCEORDER", header.SOURCEORDER),
                            new SugarParameter("@SKUSEQ", skuSeq),
                            new SugarParameter("@ORDERPREFIX", orderId + "-%")
                        });
                        if (updatedTasks != pendingTasks.Rows.Count)
                            throw new InvalidOperationException("堆垛机任务已被 WCS 领取，请刷新后重试");

                        string remark = AppendRemarkTag(header.REMARK, AbnormalTag + ":取消当前规格:" + reason);
                        int updatedHeader = db.Ado.ExecuteCommand(@"
UPDATE wms_bill_putoutheader
SET STATE=5, REMARK=@REMARK, LASTEDITOR=@EDITOR, LASTEDITTIME=NOW()
WHERE ID=@ID AND ORDERID=@ORDERID AND SKUSEQ=@SKUSEQ
  AND TARGET='1002' AND STATE=0 AND IFNULL(QUESTFLAG,0)=0", new List<SugarParameter>
                        {
                            new SugarParameter("@REMARK", remark),
                            new SugarParameter("@EDITOR", editor),
                            new SugarParameter("@ID", header.ID),
                            new SugarParameter("@ORDERID", orderId),
                            new SugarParameter("@SKUSEQ", skuSeq)
                        });
                        if (updatedHeader != 1)
                            throw new InvalidOperationException("出库单已下发 WCS 或状态已变化");

                        if (!OutboundCancellationStore.ReleaseLocation(db, header, editor))
                            throw new InvalidOperationException("原库位出库占用未能释放，请检查库存和库位状态");
                        int releasedForHeader = NeedleReservationStore.ReleaseForPutout(
                            db, header.CONTAINER, header.ID, header.ORDERID, editor);

                        transaction.Commit();
                        headerAffected++;
                        taskAffected += updatedTasks;
                        released++;
                        releasedNeedles += releasedForHeader;
                    }
                }
                catch (Exception ex)
                {
                    skipped++;
                    if (skipReasons.Count < 3)
                        skipReasons.Add(header.CONTAINER + "：" + ex.Message);
                }
            }

            result.AffectedCount = headerAffected;
            result.SkippedCount = skipped;
            result.ReleasedLocations = released;
            result.ReleasedNeedles = releasedNeedles;
            if (headerAffected == 0 && confirmedExcluded == 0)
            {
                result.Success = false;
                result.Message = "没有托盘取消成功。" + string.Join("；", skipReasons);
                return result;
            }

            var stateSvc = new SmallDrillWorkOrderStateService(_db.Db);
            stateSvc.RefreshProgress(orderId);
            var orderHeaders = QuerySmallDrillHeaders(orderId: orderId);
            var orderTasks = QuerySmallDrillTasks(orderInfoPrefix: orderId + "-");
            var excludedTaskKeys = new HashSet<string>(orderHeaders
                .Where(h => IsWcsCompletedPackingExcluded(h.REMARK))
                .Select(h => (h.CONTAINER ?? string.Empty) + "|" + h.SKUSEQ), StringComparer.OrdinalIgnoreCase);
            bool IsTaskExcluded(wms_stocker_task task)
            {
                return excludedTaskKeys.Contains((task.CONTAINER ?? string.Empty) + "|" + task.SKUSEQ);
            }
            bool hasRemainingHeaderWork = orderHeaders.Any(h => !IsWcsCompletedPackingExcluded(h.REMARK) && h.STATE >= 0 && h.STATE <= 2);
            bool hasRemainingTaskWork = orderTasks.Any(t => !IsTaskExcluded(t) && t.STATE >= 0 && t.STATE <= 2);
            bool hasAwaitingSwap = orderHeaders.Any(IsAbnormalAwaitingSwapHeader);
            var currentSpecHeaders = orderHeaders.Where(h => h.SKUSEQ == skuSeq).ToList();
            var currentSpecTasks = orderTasks.Where(t => t.SKUSEQ == skuSeq).ToList();
            bool hasCurrentSpecWork = currentSpecHeaders.Any(h => !IsWcsCompletedPackingExcluded(h.REMARK) && h.STATE >= 0 && h.STATE <= 2)
                || currentSpecTasks.Any(t => !IsTaskExcluded(t) && t.STATE >= 0 && t.STATE <= 2);
            bool hasNextSpec = orderHeaders.Any(h => h.SKUSEQ > skuSeq
                && h.STATE >= 0 && h.STATE <= 2
                && !IsReplacementRemark(h.REMARK)
                && !IsWcsCompletedPackingExcluded(h.REMARK));

            if (!hasCurrentSpecWork && hasNextSpec && !hasAwaitingSwap)
            {
                int nextSkuSeq = orderHeaders
                    .Where(h => h.SKUSEQ > skuSeq && h.STATE >= 0 && h.STATE <= 2
                        && !IsReplacementRemark(h.REMARK)
                        && !IsWcsCompletedPackingExcluded(h.REMARK))
                    .Select(h => h.SKUSEQ)
                    .DefaultIfEmpty(0)
                    .Min();
                stateSvc.SetCurrentSkuSeq(orderId, nextSkuSeq, editor);
                int activated = ActivatePendingTasksToNormal(orderId, nextSkuSeq, editor);
                if (activated > 0)
                {
                    result.NextSkuSeq = nextSkuSeq;
                    stateSvc.SyncRunningSubState(orderId);
                }
            }
            else if (!hasRemainingHeaderWork && !hasRemainingTaskWork && !hasAwaitingSwap)
            {
                stateSvc.Cancel(orderId, editor, reason);
                var next = ActivateNextWorkOrder(orderId, editor, ip);
                result.NextOrderId = next.Success ? next.NextOrderId : string.Empty;
            }
            else
            {
                stateSvc.SyncRunningSubState(orderId);
            }

            result.Success = true;
            result.Message = string.Format(
                "规格 SKUSEQ={0} 未下发托盘取消成功 {1} 个，已下发且完成后人工确认排除 {2} 个，跳过 {3} 个；更新任务 {4} 条，释放库位 {5} 个，解除单针预占 {6} 支。",
                skuSeq, headerAffected, confirmedExcluded, skipped, taskAffected, released, releasedNeedles);
            if (skipReasons.Count > 0)
                result.Message += "跳过原因：" + string.Join("；", skipReasons);
            if (!string.IsNullOrEmpty(result.NextOrderId))
                result.Message += "已自动开启下一工单 " + result.NextOrderId + "。";
            else if (hasNextSpec || hasRemainingHeaderWork || hasRemainingTaskWork || hasAwaitingSwap)
                result.Message += "工单仍有后续规格、在途任务或待换料异常，保持进行中。";

            LOGService.WriteOperateLogT(result.Message, logTitle, ip ?? string.Empty);
            return result;
        }

        #region 树形与规格

        private SmallDrillWorkOrderTreeNode BuildWorkOrderNode(string orderId, List<wms_bill_putoutheader> headers, List<wms_stocker_task> allTasks)
        {
            var orderTasks = allTasks
                .Where(t => t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-", StringComparison.Ordinal))
                .ToList();

            string workname = orderTasks.Select(t => t.WORKNAME).FirstOrDefault(w => !string.IsNullOrWhiteSpace(w)) ?? orderId;

            var specNodes = headers
                .GroupBy(h => h.SKUSEQ)
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var list = g.ToList();
                    return new SmallDrillWorkOrderTreeNode
                    {
                        NodeId = orderId + "-S" + g.Key,
                        IsSpec = true,
                        OrderId = orderId,
                        Workname = workname,
                        SkuSeq = g.Key,
                        Spec = list.Select(x => x.SOURCEORDER).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty,
                        DemandQty = GetDemandQty(list),
                        ActiveQty = GetActiveQty(list),
                        DoneTrays = list.Count(x => !IsWcsCompletedPackingExcluded(x.REMARK) && x.STATE == 3),
                        AbnormalTrays = list.Count(x => !IsWcsCompletedPackingExcluded(x.REMARK) && x.STATE == 5),
                        PendingTrays = list.Count(x => !IsWcsCompletedPackingExcluded(x.REMARK) && x.STATE >= 0 && x.STATE <= 2),
                        CreateTime = orderTasks.Where(t => t.SKUSEQ == g.Key).Any()
                            ? orderTasks.Where(t => t.SKUSEQ == g.Key).Min(t => t.CREATETIME)
                            : list.Min(x => x.CREATETIME)
                    };
                })
                .ToList();

            int pendingTrays = headers.Count(h => !IsWcsCompletedPackingExcluded(h.REMARK) && h.STATE >= 0 && h.STATE <= 2);
            int doneTrays = headers.Count(h => !IsWcsCompletedPackingExcluded(h.REMARK) && h.STATE == 3);
            int abnormalTrays = headers.Count(h => !IsWcsCompletedPackingExcluded(h.REMARK) && h.STATE == 5);
            string queueStatus = ResolveQueueStatus(headers, orderTasks, pendingTrays, doneTrays, abnormalTrays);

            return new SmallDrillWorkOrderTreeNode
            {
                NodeId = orderId,
                IsSpec = false,
                OrderId = orderId,
                Workname = workname,
                QueueStatus = queueStatus,
                QueueStatusText = MapQueueStatusText(queueStatus),
                CreateTime = orderTasks.Any()
                    ? orderTasks.Min(t => t.CREATETIME)
                    : headers.Min(h => h.CREATETIME),
                DemandQty = specNodes.Sum(s => s.DemandQty),
                ActiveQty = specNodes.Sum(s => s.ActiveQty),
                DoneTrays = doneTrays,
                AbnormalTrays = abnormalTrays,
                PendingTrays = pendingTrays,
                SkuCount = specNodes.Count,
                Children = specNodes
            };
        }

        private bool EnsureCurrentExecutingSpec(string orderId, int skuSeq, out string error)
        {
            error = string.Empty;
            orderId = (orderId ?? string.Empty).Trim();

            var allHeaders = QuerySmallDrillHeaders();
            var allTasks = QuerySmallDrillTasks();
            var orderHeaders = allHeaders
                .Where(h => string.Equals((h.ORDERID ?? string.Empty).Trim(), orderId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (orderHeaders.Count == 0)
            {
                error = "工单不存在";
                return false;
            }

            var orderTasks = allTasks
                .Where(t => t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-", StringComparison.Ordinal))
                .ToList();
            var woNode = BuildWorkOrderNode(orderId, orderHeaders, orderTasks);

            if (woNode.QueueStatus != "active")
            {
                error = "仅进行中的工单可操作";
                return false;
            }

            int executingSkuSeq = ResolveCurrentSkuSeq(orderId, allHeaders, allTasks);
            if (executingSkuSeq <= 0 || skuSeq != executingSkuSeq)
            {
                error = "仅当前正在执行的规格可换料或标记异常";
                return false;
            }

            return true;
        }

        private static int GetDemandQty(List<wms_bill_putoutheader> specHeaders)
        {
            return specHeaders.Count(h => !IsReplacementRemark(h.REMARK)
                && !IsWcsCompletedPackingExcluded(h.REMARK));
        }

        private static int GetActiveQty(List<wms_bill_putoutheader> specHeaders)
        {
            return specHeaders.Count(h => !IsWcsCompletedPackingExcluded(h.REMARK)
                && h.STATE >= 0 && h.STATE <= 3);
        }

        private static bool CanSwapWithinDemand(List<wms_bill_putoutheader> specHeaders, int demandQty)
        {
            int doneQty = specHeaders.Count(h => h.STATE == 3);
            int inProgressQty = specHeaders.Count(h => h.STATE >= 0 && h.STATE <= 2);
            return doneQty + inProgressQty < demandQty;
        }

        private static bool IsReplacementRemark(string remark)
        {
            return !string.IsNullOrEmpty(remark) && remark.Contains(ReplacementTag);
        }

        private static bool IsWcsCompletedPackingExcluded(string remark)
        {
            return !string.IsNullOrEmpty(remark)
                && remark.IndexOf(WcsCompletedPackingExcludedTag, StringComparison.Ordinal) >= 0;
        }

        private static string ParseReplacedContainer(string remark)
        {
            if (string.IsNullOrEmpty(remark))
            {
                return string.Empty;
            }

            int idx = remark.IndexOf(ReplacedContainerTag, StringComparison.Ordinal);
            if (idx < 0)
            {
                return string.Empty;
            }

            return remark.Substring(idx + ReplacedContainerTag.Length).Trim().Split('|')[0].Trim();
        }

        private static string ParseRootContainer(string remark, string container)
        {
            if (!string.IsNullOrEmpty(remark))
            {
                int rootIdx = remark.IndexOf(RootContainerTag, StringComparison.Ordinal);
                if (rootIdx >= 0)
                {
                    string root = remark.Substring(rootIdx + RootContainerTag.Length).Trim().Split('|')[0].Trim();
                    if (!string.IsNullOrWhiteSpace(root))
                    {
                        return root;
                    }
                }
            }

            if (IsReplacementRemark(remark))
            {
                string replaced = ParseReplacedContainer(remark);
                if (!string.IsNullOrWhiteSpace(replaced))
                {
                    return replaced;
                }
            }

            return (container ?? string.Empty).Trim();
        }

        private static string BuildReplacementRemark(wms_bill_putoutheader abnormalHeader, string abnormalContainer)
        {
            abnormalContainer = (abnormalContainer ?? string.Empty).Trim();
            string rootContainer = ParseRootContainer(abnormalHeader?.REMARK, abnormalContainer);
            string remark = SmallDrillRemark + "|" + ReplacementTag + "|" + ReplacedContainerTag + abnormalContainer;
            if (!string.IsNullOrWhiteSpace(rootContainer)
                && !string.Equals(rootContainer, abnormalContainer, StringComparison.OrdinalIgnoreCase))
            {
                remark += "|" + RootContainerTag + rootContainer;
            }

            return remark;
        }

        private bool HasReplacementForContainer(string orderId, int skuSeq, string container)
        {
            if (string.IsNullOrWhiteSpace(container))
            {
                return false;
            }

            string replacedTag = ReplacedContainerTag + container.Trim();
            var rows = GetSnapshotRows(orderId);
            if (rows != null)
            {
                return rows.Any(h =>
                    h.SKUSEQ == skuSeq
                    && h.REMARK != null
                    && h.REMARK.Contains(ReplacementTag)
                    && h.REMARK.Contains(replacedTag));
            }

            return _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && h.SKUSEQ == skuSeq
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.REMARK.Contains(ReplacementTag)
                    && h.REMARK.Contains(replacedTag)
                    && h.TARGET == SmallDrillTarget)
                .Any();
        }

        private static string AppendRemarkTag(string remark, string tag)
        {
            if (string.IsNullOrWhiteSpace(remark))
            {
                return SmallDrillRemark + "|" + tag;
            }

            if (remark.Contains(tag))
            {
                return remark;
            }

            return remark + "|" + tag;
        }

        private bool HasSpec(string orderId, int skuSeq)
        {
            var rows = GetSnapshotRows(orderId);
            if (rows != null)
            {
                return rows.Any(h => h.SKUSEQ == skuSeq);
            }

            return _putoutHeaderService.Query(h =>
                h.ORDERID == orderId
                && h.SKUSEQ == skuSeq
                && h.REMARK != null
                && h.REMARK.Contains(SmallDrillRemark)
                && h.TARGET == SmallDrillTarget).Any();
        }

        private bool HasNextSpec(string orderId, int currentSkuSeq, List<wms_bill_putoutheader> allHeaders)
        {
            return allHeaders.Any(h =>
                OrderIdEquals(h.ORDERID, orderId)
                && h.SKUSEQ == currentSkuSeq + 1
                && h.REMARK != null
                && h.REMARK.Contains(SmallDrillRemark)
                && h.TARGET == SmallDrillTarget);
        }

        /// <summary>
        /// 下一规格是否存在可激活的 PRE_FETCH 任务（已全部取消/异常的规格不算）。
        /// </summary>
        private bool HasActivatableNextSpec(string orderId, int currentSkuSeq)
        {
            int nextSkuSeq = currentSkuSeq + 1;
            if (!HasSpec(orderId, nextSkuSeq))
            {
                return false;
            }

            return QueryPendingPrefetchTasksForOrder(orderId, nextSkuSeq).Count > 0;
        }

        #endregion

        #region 状态与队列

        private List<wms_bill_putoutheader> QuerySmallDrillHeaders(Func<wms_bill_putoutheader, bool> extraFilter = null, DateTime? createTimeFrom = null, string orderId = null)
        {
            // 日期/工单号条件下推到 SQL，避免把 1.7 万条历史出库头全部读进内存再过滤
            List<wms_bill_putoutheader> list;
            bool useFullCache = !createTimeFrom.HasValue && string.IsNullOrEmpty(orderId);

            if (useFullCache && _headersCacheAll != null)
            {
                list = _headersCacheAll;
            }
            else if (createTimeFrom.HasValue && !string.IsNullOrEmpty(orderId))
            {
                DateTime from = createTimeFrom.Value;
                string oid = orderId.Trim();
                list = _putoutHeaderService
                    .Query(h =>
                        h.ORDERID == oid
                        && h.REMARK != null
                        && h.REMARK.Contains(SmallDrillRemark)
                        && h.TARGET == SmallDrillTarget
                        && h.CREATETIME >= from)
                    .ToList();
            }
            else if (!string.IsNullOrEmpty(orderId))
            {
                string oid = orderId.Trim();
                list = _putoutHeaderService
                    .Query(h =>
                        h.ORDERID == oid
                        && h.REMARK != null
                        && h.REMARK.Contains(SmallDrillRemark)
                        && h.TARGET == SmallDrillTarget)
                    .ToList();
            }
            else if (createTimeFrom.HasValue)
            {
                DateTime from = createTimeFrom.Value;
                list = _putoutHeaderService
                    .Query(h =>
                        h.REMARK != null
                        && h.REMARK.Contains(SmallDrillRemark)
                        && h.TARGET == SmallDrillTarget
                        && h.ORDERID != null
                        && h.ORDERID != ""
                        && h.CREATETIME >= from)
                    .ToList();
            }
            else
            {
                list = _putoutHeaderService
                    .Query(h =>
                        h.REMARK != null
                        && h.REMARK.Contains(SmallDrillRemark)
                        && h.TARGET == SmallDrillTarget
                        && h.ORDERID != null
                        && h.ORDERID != "")
                    .ToList();
            }

            if (extraFilter != null)
            {
                list = list.Where(extraFilter).ToList();
            }
            else if (useFullCache)
            {
                _headersCacheAll = list;
            }

            return list;
        }

        private List<wms_stocker_task> QuerySmallDrillTasks(DateTime? createTimeFrom = null, string orderInfoPrefix = null)
        {
            bool useFullCache = !createTimeFrom.HasValue && string.IsNullOrEmpty(orderInfoPrefix);

            if (useFullCache && _tasksCacheAll != null)
            {
                return _tasksCacheAll;
            }

            if (createTimeFrom.HasValue && string.IsNullOrEmpty(orderInfoPrefix)
                && _tasksCacheWindow != null
                && _tasksCacheFrom.HasValue
                && _tasksCacheFrom.Value <= createTimeFrom.Value)
            {
                return _tasksCacheWindow;
            }

            List<wms_stocker_task> list;
            if (!string.IsNullOrEmpty(orderInfoPrefix))
            {
                string prefix = orderInfoPrefix;
                list = _taskService
                    .Query(t =>
                        t.TYPE == 2
                        && t.ENDTAXI == SmallDrillTarget
                        && t.ORDERINFO != null
                        && t.ORDERINFO != ""
                        && t.ORDERINFO.StartsWith(prefix))
                    .ToList();
            }
            else if (createTimeFrom.HasValue)
            {
                DateTime from = createTimeFrom.Value;
                list = _taskService
                    .Query(t =>
                        t.TYPE == 2
                        && t.ENDTAXI == SmallDrillTarget
                        && t.ORDERINFO != null
                        && t.ORDERINFO != ""
                        && t.CREATETIME >= from)
                    .ToList();
                _tasksCacheFrom = from;
                _tasksCacheWindow = list;
            }
            else
            {
                list = _taskService
                    .Query(t =>
                        t.TYPE == 2
                        && t.ENDTAXI == SmallDrillTarget
                        && t.ORDERINFO != null
                        && t.ORDERINFO != "")
                    .ToList();
                _tasksCacheAll = list;
            }

            return list;
        }

        /// <summary>
        /// 只读接口入口调用：把后续上百次「按工单查一次库」改成内存匹配。
        /// </summary>
        private void PrepareReadSnapshot(List<wms_bill_putoutheader> headers)
        {
            _snapshotByOrder = headers
                .Where(h => !string.IsNullOrWhiteSpace(h.ORDERID))
                .GroupBy(h => h.ORDERID.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var ids = _snapshotByOrder.Keys.ToList();
            if (ids.Count == 0)
            {
                _stateRowsByOrder = new Dictionary<string, List<wms_bill_putoutheader>>(StringComparer.OrdinalIgnoreCase);
                return;
            }

            // 未结案/进行中的单头不限时间窗，单独用一条 IN 查询取回，保证与原逻辑完全一致
            var stateRows = _putoutHeaderService
                .Query(h =>
                    ids.Contains(h.ORDERID)
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget
                    && h.STATE >= 0
                    && h.STATE <= 2
                    && !h.REMARK.Contains(WcsCompletedPackingExcludedTag))
                .ToList();

            _stateRowsByOrder = stateRows
                .Where(h => !string.IsNullOrWhiteSpace(h.ORDERID))
                .GroupBy(h => h.ORDERID.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        }

        private List<wms_bill_putoutheader> GetSnapshotRows(string orderId)
        {
            if (_snapshotByOrder == null)
            {
                return null;
            }

            List<wms_bill_putoutheader> rows;
            return _snapshotByOrder.TryGetValue((orderId ?? string.Empty).Trim(), out rows)
                ? rows
                : new List<wms_bill_putoutheader>();
        }

        private List<wms_bill_putoutheader> GetStateRows(string orderId)
        {
            if (_stateRowsByOrder == null)
            {
                return null;
            }

            List<wms_bill_putoutheader> rows;
            return _stateRowsByOrder.TryGetValue((orderId ?? string.Empty).Trim(), out rows)
                ? rows
                : new List<wms_bill_putoutheader>();
        }

        private static string ResolveQueueStatus(
            List<wms_bill_putoutheader> headers,
            List<wms_stocker_task> orderTasks,
            int pendingTrays,
            int doneTrays,
            int abnormalTrays)
        {
            // 仍有待换料的异常托盘（非取消结案、未已换料）时，工单应保持在「进行中」
            if (pendingTrays == 0 && abnormalTrays > 0 && HasAbnormalAwaitingSwap(headers))
            {
                return "active";
            }

            if (pendingTrays == 0 && doneTrays > 0 && abnormalTrays == 0)
            {
                return "completed";
            }

            if (pendingTrays == 0 && abnormalTrays > 0 && doneTrays == 0)
            {
                return "abnormal";
            }

            if (pendingTrays == 0 && doneTrays > 0)
            {
                return abnormalTrays > 0 ? "abnormal" : "completed";
            }

            bool hasNormalActive = orderTasks.Any(t =>
                string.Equals(t.TASKMODE, "NORMAL", StringComparison.OrdinalIgnoreCase)
                && t.STATE >= 0
                && t.STATE <= 2);

            bool hasInProgressHeader = headers.Any(h => h.STATE >= 1 && h.STATE <= 2);
            if (hasNormalActive || hasInProgressHeader)
            {
                return "active";
            }

            bool hasProgress = doneTrays > 0 || abnormalTrays > 0;
            if (pendingTrays > 0 && !hasProgress)
            {
                return "waiting";
            }

            if (pendingTrays > 0)
            {
                return "active";
            }

            return abnormalTrays > 0 ? "abnormal" : "completed";
        }

        /// <summary>
        /// 异常托盘中是否仍有待换料（已标记异常、未换料完成、非取消结案）。
        /// </summary>
        private static bool HasAbnormalAwaitingSwap(List<wms_bill_putoutheader> headers)
        {
            return headers != null && headers.Any(IsAbnormalAwaitingSwapHeader);
        }

        private static bool IsAbnormalAwaitingSwapHeader(wms_bill_putoutheader header)
        {
            return header != null
                && header.STATE == 5
                && !IsReplacementRemark(header.REMARK)
                && !HasSwappedOutRemark(header.REMARK)
                && !IsClosureAbnormalRemark(header.REMARK)
                && !IsWcsCompletedPackingExcluded(header.REMARK);
        }

        private static bool HasSwappedOutRemark(string remark)
        {
            return !string.IsNullOrEmpty(remark) && remark.Contains("已换料");
        }

        /// <summary>
        /// 取消规格/整单标记的异常视为结案，不再保留在进行中。
        /// </summary>
        private static bool IsClosureAbnormalRemark(string remark)
        {
            if (string.IsNullOrEmpty(remark))
            {
                return false;
            }

            return remark.Contains("取消") || remark.Contains("强制结案");
        }

        private void NormalizeQueueStatusForManualAdvance(
            SmallDrillWorkOrderTreeNode node,
            bool isCurrentOrder,
            List<SmallDrillWorkOrderTreeNode> orderGroups)
        {
            if (!isCurrentOrder)
            {
                return;
            }

            if (node.QueueStatus == "completed" && HasWaitingWorkOrders(node.OrderId, orderGroups))
            {
                node.QueueStatus = "active";
                node.QueueStatusText = "待开启下一工单";
                return;
            }

            if (node.QueueStatus == "waiting" && (node.DoneTrays > 0 || node.AbnormalTrays > 0))
            {
                node.QueueStatus = "active";
                node.QueueStatusText = MapQueueStatusText("active");
            }
        }

        /// <summary>
        /// 进行中(ACTIVE/ABNORMAL)的工单可能早于列表时间窗，强制补入其出库头，保证页面 Active 区不丢单。
        /// </summary>
        private void EnsureRunningOrdersIncluded(ref List<wms_bill_putoutheader> headers)
        {
            if (headers == null)
            {
                headers = new List<wms_bill_putoutheader>();
            }

            var runningIds = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => x.STATUS == "ACTIVE" || x.STATUS == "ABNORMAL")
                .ToList()
                .Select(x => (x.ORDERID ?? string.Empty).Trim())
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (runningIds.Count == 0)
            {
                return;
            }

            var present = new HashSet<string>(
                headers.Where(h => !string.IsNullOrWhiteSpace(h.ORDERID)).Select(h => h.ORDERID.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var missing = runningIds.Where(id => !present.Contains(id)).ToList();
            if (missing.Count == 0)
            {
                return;
            }

            var extra = _putoutHeaderService.Query(h =>
                    h.ORDERID != null && h.ORDERID != ""
                    && missing.Contains(h.ORDERID)
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget)
                .ToList();
            if (extra.Count > 0)
            {
                headers = headers.Concat(extra).ToList();
            }
        }

        /// <summary>
        /// 用主表状态覆盖工单节点状态（主表权威）。无主表行的历史工单保留实时计算结果（回填前兼容）。
        /// CANCELLED / FORCECLOSED 归入历史区（abnormal），文案体现原语义。
        /// </summary>
        private void ApplyWorkOrderStatusFromMainTable(List<SmallDrillWorkOrderTreeNode> orderGroups)
        {
            if (orderGroups == null || orderGroups.Count == 0)
            {
                return;
            }

            var orderIds = orderGroups
                .Select(n => (n.OrderId ?? string.Empty).Trim())
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (orderIds.Count == 0)
            {
                return;
            }

            var rows = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => orderIds.Contains(x.ORDERID))
                .ToList();
            if (rows.Count == 0)
            {
                return;
            }

            var map = rows
                .GroupBy(r => (r.ORDERID ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.LASTEDITTIME).First(), StringComparer.OrdinalIgnoreCase);

            foreach (var node in orderGroups)
            {
                wms_smalldrill_workorder wo;
                if (!map.TryGetValue((node.OrderId ?? string.Empty).Trim(), out wo) || wo == null)
                {
                    continue;
                }

                node.SkuCount = wo.SKU_COUNT;
                node.LastEditTime = wo.LASTEDITTIME;
                switch ((wo.STATUS ?? string.Empty).Trim().ToUpperInvariant())
                {
                    case "ACTIVE":
                        node.QueueStatus = "active";
                        node.QueueStatusText = MapQueueStatusText("active");
                        break;
                    case "ABNORMAL":
                        node.QueueStatus = "active";
                        node.QueueStatusText = "进行中(待换料)";
                        break;
                    case "WAITING":
                        node.QueueStatus = "waiting";
                        node.QueueStatusText = MapQueueStatusText("waiting");
                        break;
                    case "COMPLETED":
                        node.QueueStatus = "completed";
                        node.QueueStatusText = MapQueueStatusText("completed");
                        break;
                    case "CANCELLED":
                        node.QueueStatus = "abnormal";
                        node.QueueStatusText = "整单取消";
                        break;
                    case "FORCECLOSED":
                        node.QueueStatus = "abnormal";
                        node.QueueStatusText = "强制结案";
                        break;
                }
            }
        }

        private void RefreshAndSyncWorkOrderState(string orderId)
        {
            var svc = new SmallDrillWorkOrderStateService(_db.Db);
            svc.RefreshProgress(orderId);
            svc.SyncRunningSubState(orderId);
        }

        private string ResolveCurrentOrderId(List<SmallDrillWorkOrderTreeNode> orders, List<wms_stocker_task> tasks)
        {
            // 主表权威：只认主表中 ACTIVE/ABNORMAL 的工单为“进行中”
            var activeWo = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => x.STATUS == "ACTIVE" || x.STATUS == "ABNORMAL")
                .OrderBy(x => x.ACTIVATED_TIME)
                .First();
            if (activeWo != null && !string.IsNullOrWhiteSpace(activeWo.ORDERID))
            {
                return activeWo.ORDERID.Trim();
            }

            // 兼容：主表无执行中记录（历史未回填/刚完成等待开启）时，回退到节点/任务推导
            var active = orders
                .Where(s => s.QueueStatus == "active")
                .OrderByDescending(n => n.CreateTime)
                .FirstOrDefault();
            if (active != null)
            {
                return active.OrderId;
            }

            return tasks
                .Where(t =>
                    string.Equals(t.TASKMODE, "NORMAL", StringComparison.OrdinalIgnoreCase)
                    && t.STATE >= 0
                    && t.STATE <= 2
                    && !string.IsNullOrWhiteSpace(t.ORDERINFO))
                .OrderBy(t => t.CREATETIME)
                .Select(t => ExtractOrderIdFromOrderInfo(t.ORDERINFO))
                .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
        }

        private static int ResolveCurrentSkuSeq(string orderId, List<wms_bill_putoutheader> headers, List<wms_stocker_task> tasks)
        {
            if (string.IsNullOrWhiteSpace(orderId))
            {
                return 0;
            }

            var orderHeaders = headers
                .Where(h => string.Equals((h.ORDERID ?? string.Empty).Trim(), orderId.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            var excludedTaskKeys = new HashSet<string>(orderHeaders
                .Where(h => IsWcsCompletedPackingExcluded(h.REMARK))
                .Select(h => (h.CONTAINER ?? string.Empty) + "|" + h.SKUSEQ), StringComparer.OrdinalIgnoreCase);
            var orderTasks = tasks.Where(t =>
                t.ORDERINFO != null && t.ORDERINFO.StartsWith(orderId + "-", StringComparison.Ordinal)
                && !excludedTaskKeys.Contains((t.CONTAINER ?? string.Empty) + "|" + t.SKUSEQ)).ToList();

            int? fromTask = orderTasks
                .Where(t => string.Equals(t.TASKMODE, "NORMAL", StringComparison.OrdinalIgnoreCase) && t.STATE >= 0 && t.STATE <= 2)
                .OrderBy(t => t.SKUSEQ)
                .Select(t => (int?)t.SKUSEQ)
                .FirstOrDefault();

            if (fromTask.HasValue && fromTask.Value > 0)
            {
                return fromTask.Value;
            }

            int? fromHeader = orderHeaders
                .Where(h => !IsWcsCompletedPackingExcluded(h.REMARK) && h.STATE >= 1 && h.STATE <= 2)
                .OrderBy(h => h.SKUSEQ)
                .Select(h => (int?)h.SKUSEQ)
                .FirstOrDefault();

            if (fromHeader.HasValue && fromHeader.Value > 0)
            {
                return fromHeader.Value;
            }

            // 全部标记异常待换料时，无 NORMAL 任务/在途单头，仍视为当前执行规格
            int? fromAwaitingSwap = orderHeaders
                .GroupBy(h => h.SKUSEQ)
                .Where(g => g.Any(IsAbnormalAwaitingSwapHeader))
                .OrderBy(g => g.Key)
                .Select(g => (int?)g.Key)
                .FirstOrDefault();

            return fromAwaitingSwap ?? 0;
        }

        private int ResolveAdvanceFromSkuSeq(string orderId, List<wms_bill_putoutheader> headers, List<wms_stocker_task> tasks)
        {
            orderId = (orderId ?? string.Empty).Trim();
            int executing = ResolveCurrentSkuSeq(orderId, headers, tasks);
            if (executing > 0)
            {
                if (!HasBlockingWork(orderId, executing) && HasActivatableNextSpec(orderId, executing))
                {
                    return executing;
                }

                return 0;
            }

            var orderHeaders = headers
                .Where(h => OrderIdEquals(h.ORDERID, orderId))
                .ToList();
            foreach (int sku in orderHeaders.Select(h => h.SKUSEQ).Distinct().OrderByDescending(s => s))
            {
                if (HasBlockingWork(orderId, sku) || !HasNextSpec(orderId, sku, headers))
                {
                    continue;
                }

                bool hasProgress = orderHeaders.Any(h => h.SKUSEQ == sku && (h.STATE == 3 || h.STATE == 5));
                if (hasProgress)
                {
                    return sku;
                }
            }

            return 0;
        }

        private static bool OrderIdEquals(string left, string right)
        {
            return string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private bool HasBlockingWork(string orderId, int? skuSeq)
        {
            var rows = GetStateRows(orderId);
            if (rows != null)
            {
                return rows.Any(h => skuSeq == null || h.SKUSEQ == skuSeq.Value);
            }

            return _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && (skuSeq == null || h.SKUSEQ == skuSeq.Value)
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget
                    && h.STATE >= 0
                    && h.STATE <= 2)
                .Any();
        }

        private bool HasWaitingWorkOrders(string currentOrderId, List<SmallDrillWorkOrderTreeNode> orderGroups = null)
        {
            if (!string.IsNullOrWhiteSpace(FindNextPendingOrderId(currentOrderId)))
            {
                return true;
            }

            return FindNextWaitingOrderIdFromQueue(currentOrderId, orderGroups) != null;
        }

        private bool ResolveCanActivateNextOrder(string currentOrderId, List<SmallDrillWorkOrderTreeNode> orderGroups = null)
        {
            currentOrderId = (currentOrderId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(currentOrderId) && HasBlockingWork(currentOrderId, null))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(FindNextPendingOrderId(currentOrderId))
                && FindNextWaitingOrderIdFromQueue(currentOrderId, orderGroups) == null)
            {
                return false;
            }

            if (HasOtherExecutingWorkOrder(currentOrderId, orderGroups))
            {
                return false;
            }

            return true;
        }

        private string ExplainCanActivateNextOrderBlock(string currentOrderId, List<SmallDrillWorkOrderTreeNode> orderGroups)
        {
            currentOrderId = (currentOrderId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(currentOrderId) && HasBlockingWork(currentOrderId, null))
            {
                var currentNode = orderGroups?.FirstOrDefault(n => OrderIdEquals(n.OrderId, currentOrderId));
                int pending = currentNode?.PendingTrays ?? -1;
                return string.Format("当前工单仍有未结案单头(STATE 0~2)，待处理={0}", pending);
            }

            if (string.IsNullOrWhiteSpace(FindNextPendingOrderId(currentOrderId))
                && FindNextWaitingOrderIdFromQueue(currentOrderId, orderGroups) == null)
            {
                return "等待队列中没有可开启的下一工单";
            }

            string blockingOrderId = FindOtherExecutingWorkOrderId(currentOrderId, orderGroups);
            if (!string.IsNullOrWhiteSpace(blockingOrderId))
            {
                return string.Format("系统认为工单 {0} 仍在执行（在途单头或堆垛机任务）", blockingOrderId);
            }

            return "未知原因";
        }

        private static SmallDrillWorkOrderTreeNode FindNextWaitingOrderIdFromQueue(
            string currentOrderId,
            List<SmallDrillWorkOrderTreeNode> orderGroups)
        {
            currentOrderId = (currentOrderId ?? string.Empty).Trim();
            if (orderGroups == null || orderGroups.Count == 0)
            {
                return null;
            }

            return orderGroups
                .Where(n => string.Equals(n.QueueStatus, "waiting", StringComparison.OrdinalIgnoreCase))
                .Where(n => !OrderIdEquals(n.OrderId, currentOrderId))
                .OrderBy(n => n.CreateTime)
                .FirstOrDefault();
        }

        /// <summary>
        /// 是否存在其它工单正在执行（单头在途/待装盘，或 NORMAL 任务 STATE≥1）。
        /// 等待队列（仅 PRE_FETCH、单头 STATE=0）不算执行中。
        /// </summary>
        private bool HasOtherExecutingWorkOrder(string currentOrderId, List<SmallDrillWorkOrderTreeNode> orderGroups = null)
        {
            return !string.IsNullOrWhiteSpace(FindOtherExecutingWorkOrderId(currentOrderId, orderGroups));
        }

        /// <summary>
        /// 返回正在阻塞「开启下一工单」的其它工单号；无则 null。
        /// 已完成/异常队列中的残留 NORMAL 任务不再视为执行中（除非单头仍在 STATE 1~2）。
        /// </summary>
        private string FindOtherExecutingWorkOrderId(string currentOrderId, List<SmallDrillWorkOrderTreeNode> orderGroups = null)
        {
            currentOrderId = (currentOrderId ?? string.Empty).Trim();

            // 主表权威：已终止（完成/取消/强制结案）的工单即便残留 STATE 1/2 单头或 NORMAL 任务，
            // 也不应被视为“执行中”，避免历史未清理数据阻塞“开启下一工单”。
            var closedOrderIds = GetTerminallyClosedOrderIds();

            var normalTasks = _taskService
                .Query(t =>
                    t.TYPE == 2
                    && t.ENDTAXI == SmallDrillTarget
                    && t.STATE >= 0
                    && t.STATE <= 2
                    && t.ORDERINFO != null
                    && t.ORDERINFO != "")
                .Where(t => IsNormalTaskMode(t))
                .ToList();

            if (orderGroups != null && orderGroups.Count > 0)
            {
                foreach (var node in orderGroups)
                {
                    if (OrderIdEquals(node.OrderId, currentOrderId))
                    {
                        continue;
                    }

                    if (string.Equals(node.QueueStatus, "waiting", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (closedOrderIds.Contains((node.OrderId ?? string.Empty).Trim()))
                    {
                        continue;
                    }

                    if (IsTerminalQueueStatus(node.QueueStatus))
                    {
                        if (HasPutoutHeaderInProgress(node.OrderId))
                        {
                            return node.OrderId;
                        }

                        continue;
                    }

                    if (string.Equals(node.QueueStatus, "active", StringComparison.OrdinalIgnoreCase))
                    {
                        if (HasPutoutHeaderInProgress(node.OrderId))
                        {
                            return node.OrderId;
                        }

                        if (HasNormalTaskInProgressForOrder(node.OrderId, normalTasks))
                        {
                            return node.OrderId;
                        }
                    }
                }

                foreach (string orderId in normalTasks
                    .Where(t => t.STATE >= 1)
                    .Select(t => ExtractOrderIdFromOrderInfo(t.ORDERINFO))
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (OrderIdEquals(orderId, currentOrderId))
                    {
                        continue;
                    }

                    if (orderGroups.Any(n => OrderIdEquals(n.OrderId, orderId)))
                    {
                        continue;
                    }

                    if (closedOrderIds.Contains((orderId ?? string.Empty).Trim()))
                    {
                        continue;
                    }

                    if (HasPutoutHeaderInProgress(orderId))
                    {
                        return orderId;
                    }
                }

                return null;
            }

            foreach (string orderId in normalTasks
                .Where(t => t.STATE >= 1)
                .Select(t => ExtractOrderIdFromOrderInfo(t.ORDERINFO))
                .Where(id => !string.IsNullOrWhiteSpace(id) && !OrderIdEquals(id, currentOrderId))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (closedOrderIds.Contains((orderId ?? string.Empty).Trim()))
                {
                    continue;
                }

                if (HasPutoutHeaderInProgress(orderId))
                {
                    return orderId;
                }

                if (HasNormalTaskInProgressForOrder(orderId, normalTasks))
                {
                    return orderId;
                }
            }

            return null;
        }

        /// <summary>
        /// 主表中已终止（完成/取消/强制结案）的工单号集合，其残留数据不再视为执行中。
        /// </summary>
        private HashSet<string> GetTerminallyClosedOrderIds()
        {
            var ids = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => x.STATUS == SmallDrillWorkOrderStateService.StatusCompleted
                    || x.STATUS == SmallDrillWorkOrderStateService.StatusCancelled
                    || x.STATUS == SmallDrillWorkOrderStateService.StatusForceClosed)
                .ToList()
                .Select(x => (x.ORDERID ?? string.Empty).Trim())
                .Where(id => id.Length > 0)
                .ToList();
            return new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        }

        private static bool IsTerminalQueueStatus(string queueStatus)
        {
            return string.Equals(queueStatus, "completed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(queueStatus, "abnormal", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasNormalTaskInProgressForOrder(string orderId, List<wms_stocker_task> normalTasks)
        {
            return normalTasks.Any(t =>
                t.STATE >= 1
                && OrderIdEquals(ExtractOrderIdFromOrderInfo(t.ORDERINFO), orderId));
        }

        private static bool IsWaitingQueueOrder(string orderId, List<SmallDrillWorkOrderTreeNode> orderGroups)
        {
            if (orderGroups == null || orderGroups.Count == 0)
            {
                return false;
            }

            return orderGroups.Any(n =>
                OrderIdEquals(n.OrderId, orderId)
                && string.Equals(n.QueueStatus, "waiting", StringComparison.OrdinalIgnoreCase));
        }

        private bool HasPutoutHeaderInProgress(string orderId)
        {
            var rows = GetStateRows(orderId);
            if (rows != null)
            {
                return rows.Any(h => h.STATE == 1 || h.STATE == 2);
            }

            return _putoutHeaderService.Query(h =>
                    h.ORDERID == orderId
                    && h.REMARK != null
                    && h.REMARK.Contains(SmallDrillRemark)
                    && h.TARGET == SmallDrillTarget
                    && (h.STATE == 1 || h.STATE == 2))
                .Any();
        }

        private bool HasOtherActiveWorkOrder(string currentOrderId)
        {
            return HasOtherExecutingWorkOrder(currentOrderId);
        }

        private List<SmallDrillWorkOrderTreeNode> BuildWorkOrderGroupList(int historyDays)
        {
            if (_builtGroupCache != null)
            {
                return _builtGroupCache;
            }

            if (historyDays <= 0)
            {
                historyDays = 7;
            }

            DateTime historyFrom = DateTime.Now.AddDays(-historyDays);
            var headers = QuerySmallDrillHeaders(null, historyFrom);
            var tasks = QuerySmallDrillTasks(historyFrom.AddDays(-historyDays));
            PrepareReadSnapshot(headers);

            _builtGroupCache = headers
                .GroupBy(h => h.ORDERID.Trim())
                .Select(g => BuildWorkOrderNode(g.Key, g.ToList(), tasks))
                .OrderBy(n => n.CreateTime)
                .ToList();

            // 用主表状态覆盖节点状态，确保强制结案/取消等已终止的工单不会被误判为"执行中"，从而阻塞"开启下一工单"。
            ApplyWorkOrderStatusFromMainTable(_builtGroupCache);

            return _builtGroupCache;
        }

        private string ResolveNextWaitingOrderIdFallback(string currentOrderId)
        {
            currentOrderId = (currentOrderId ?? string.Empty).Trim();
            var orderGroups = BuildWorkOrderGroupList(7);
            return FindNextWaitingOrderIdFromQueue(currentOrderId, orderGroups)?.OrderId;
        }

        private string FindNextPendingOrderId(string currentOrderId)
        {
            currentOrderId = (currentOrderId ?? string.Empty).Trim();

            if (_snapshotPendingPrefetch == null)
            {
                _snapshotPendingPrefetch = _taskService
                    .Query(t =>
                        t.TYPE == 2
                        && t.ENDTAXI == SmallDrillTarget
                        && t.STATE == 0
                        && t.ORDERINFO != null
                        && t.ORDERINFO != "")
                    .Where(t => IsPreFetchTaskMode(t) && t.SKUSEQ == 1)
                    .ToList();
            }

            var pendingTasks = _snapshotPendingPrefetch;

            return pendingTasks
                .Select(t => new { Task = t, OrderId = ExtractOrderIdFromOrderInfo(t.ORDERINFO) })
                .Where(x => !string.IsNullOrWhiteSpace(x.OrderId)
                    && !string.Equals(x.OrderId, currentOrderId, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.OrderId)
                .OrderBy(g => g.Min(x => x.Task.CREATETIME))
                .Select(g => g.Key)
                .FirstOrDefault();
        }

        private int ActivatePendingTasksToNormal(string orderId, int skuSeq, string editor)
        {
            orderId = (orderId ?? string.Empty).Trim();
            var tasks = QueryPendingPrefetchTasksForOrder(orderId, skuSeq);

            foreach (var task in tasks)
            {
                task.TASKMODE = "NORMAL";
                task.LASTEDITOR = editor;
                task.LASTEDITTIME = DateTime.Now;
                _taskService.Update(task);
            }

            return tasks.Count;
        }

        private List<wms_stocker_task> QueryPendingPrefetchTasksForOrder(string orderId, int skuSeq)
        {
            orderId = (orderId ?? string.Empty).Trim();
            return _taskService
                .Query(t =>
                    t.TYPE == 2
                    && t.ENDTAXI == SmallDrillTarget
                    && t.SKUSEQ == skuSeq
                    && t.STATE == 0
                    && t.ORDERINFO != null
                    && t.ORDERINFO != "")
                .Where(t => MatchesSmallDrillOrderInfoPrefix(t, orderId))
                .Where(t => IsPreFetchTaskMode(t))
                .ToList();
        }

        private static bool MatchesSmallDrillOrderInfoPrefix(wms_stocker_task task, string orderId)
        {
            orderId = (orderId ?? string.Empty).Trim();
            if (orderId.Length == 0)
            {
                return false;
            }

            string orderInfo = (task.ORDERINFO ?? string.Empty).Trim();
            return orderInfo.Length > 0 && orderInfo.StartsWith(orderId + "-", StringComparison.Ordinal);
        }

        private static bool IsPreFetchTaskMode(wms_stocker_task task)
        {
            return string.Equals((task.TASKMODE ?? string.Empty).Trim(), "PRE_FETCH", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNormalTaskMode(wms_stocker_task task)
        {
            return string.Equals((task.TASKMODE ?? string.Empty).Trim(), "NORMAL", StringComparison.OrdinalIgnoreCase);
        }

        #endregion

        #region 磨次选库（与 putoutbound 一致）

        private DataTable SelectAvailableOutboundByGrindFallback(string requestedSourceOrder, int quantity)
        {
            requestedSourceOrder = requestedSourceOrder?.Trim() ?? string.Empty;
            if (quantity <= 0)
            {
                return EmptyLocationTable();
            }

            if (TryParseGrindSequence(requestedSourceOrder, out _, out int targetMc))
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
                return _db.Db.Ado.GetDataTable(sql, new List<SugarParameter>
                {
                    new SugarParameter("@req", requestedSourceOrder),
                    new SugarParameter("@targetMc", targetMc)
                });
            }

            string exactSql = $@"
SELECT LOCATIONCODE, CONTAINER, SOURCEORDER, TUNNELNUM
FROM wms_base_location
WHERE SOURCEORDER = @SOURCEORDER
  AND ENABLED = 1
  AND OUTENABLED = 1
  AND CONTAINER != ''
  AND ISAVIALABLE = 0
ORDER BY LASTEDITTIME ASC, LOCATIONCODE ASC
LIMIT {quantity}";
            return _db.Db.Ado.GetDataTable(exactSql, new SugarParameter("@SOURCEORDER", requestedSourceOrder));
        }

        private static DataTable EmptyLocationTable()
        {
            return new DataTable();
        }

        private static bool TryParseGrindSequence(string sourceOrder, out string specBeforeGrind, out int targetMc)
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

        #endregion

        private void NotifyPrepareMachineQrCodeUpdate(
            string abnormalContainer,
            string newContainer,
            string actualSourceOrder,
            string editor,
            SmallDrillWorkOrderActionResult result)
        {
            string qrContent = QrCodeUpdateService.ResolveSwapContent(
                abnormalContainer,
                actualSourceOrder,
                LookupPutinBindingContent);

            var qrUpdate = QrCodeUpdateService.UpdateQRCodeList(
                new[] { newContainer },
                new[] { qrContent });

            OperationLogWriter.WriteQrCodeUpdate(
                qrUpdate.Success ? "备刀机二维码更新-成功" : "备刀机二维码更新-失败",
                qrUpdate.Success,
                qrUpdate.RequestJson,
                qrUpdate.ResponseJson,
                qrUpdate.ErrorMessage,
                qrUpdate.DurationMs,
                editor);

            if (qrUpdate.Success)
            {
                result.Message += string.Format("；已同步备刀机二维码绑定（Content={0}）", qrContent);
                return;
            }

            result.Message += "；备刀机二维码更新失败：" + (qrUpdate.ErrorMessage ?? "未知错误");
        }

        private string LookupPutinBindingContent(string container)
        {
            container = (container ?? string.Empty).Trim();
            if (container.Length == 0)
            {
                return string.Empty;
            }

            var table = _db.Db.Ado.GetDataTable(@"
SELECT b.ITEMCODE
FROM wms_bill_putinbindingheader a
INNER JOIN wms_bill_putinbindingbody b ON a.ID = b.HEADERID
WHERE a.CONTAINER = @CONTAINER
  AND a.STATE = 2
ORDER BY a.CREATETIME DESC
LIMIT 1",
                new SugarParameter("@CONTAINER", container));

            if (table == null || table.Rows.Count == 0)
            {
                return string.Empty;
            }

            return table.Rows[0][0]?.ToString()?.Trim() ?? string.Empty;
        }

        private static string ExtractOrderIdFromOrderInfo(string orderInfo)
        {
            if (string.IsNullOrWhiteSpace(orderInfo))
            {
                return string.Empty;
            }

            int idx = orderInfo.IndexOf('-');
            return idx > 0 ? orderInfo.Substring(0, idx) : orderInfo;
        }

        private static string MapQueueStatusText(string queueStatus)
        {
            switch (queueStatus)
            {
                case "active": return "进行中";
                case "waiting": return "等待中";
                case "completed": return "已完成";
                case "abnormal": return "异常结案";
                default: return queueStatus ?? string.Empty;
            }
        }

        private static string MapStateText(int state)
        {
            switch (state)
            {
                case 0: return "待出库";
                case 1: return "在途";
                case 2: return "待装盘";
                case 3: return "已装盘";
                case 5: return "异常";
                default: return "未知(" + state + ")";
            }
        }

        /// <summary>
        /// 诊断并修复卡住的进行中工单：主表为 ACTIVE/ABNORMAL，但实际已无任何待处理/在途工作。
        /// dryRun=true 只诊断预览；dryRun=false 执行修复并记录日志。
        /// </summary>
        public SmallDrillStuckOrderDiagnoseResult DiagnoseStuckOrders(bool dryRun, string editor, string ip)
        {
            var result = new SmallDrillStuckOrderDiagnoseResult
            {
                DryRun = dryRun,
                Details = new List<SmallDrillStuckOrderDiagnoseItem>(),
                UnrepairableDetails = new List<SmallDrillStuckOrderDiagnoseItem>()
            };

            editor = string.IsNullOrWhiteSpace(editor) ? "工单诊断" : editor.Trim();

            var runningOrders = _db.Db.Queryable<wms_smalldrill_workorder>()
                .Where(x => x.STATUS == SmallDrillWorkOrderStateService.StatusActive
                    || x.STATUS == SmallDrillWorkOrderStateService.StatusAbnormal)
                .OrderBy(x => x.CREATETIME)
                .ToList();
            result.TotalChecked = runningOrders.Count;

            foreach (var wo in runningOrders)
            {
                string orderId = (wo.ORDERID ?? string.Empty).Trim();
                if (orderId.Length == 0) continue;

                var headers = _putoutHeaderService.Query(h =>
                        h.ORDERID == orderId
                        && h.REMARK != null
                        && h.REMARK.Contains(SmallDrillRemark)
                        && h.TARGET == SmallDrillTarget)
                    .ToList();

                var item = new SmallDrillStuckOrderDiagnoseItem
                {
                    OrderId = orderId,
                    OldStatus = wo.STATUS,
                    HeaderCount = headers.Count,
                    CancelledHeaderCount = headers.Count(h => h.STATE == 5),
                    DoneHeaderCount = headers.Count(h => h.STATE == 3),
                    PendingHeaderCount = headers.Count(h => h.STATE >= 0 && h.STATE <= 2)
                };

                var tasks = _taskService.Query(t =>
                        t.TYPE == 2
                        && t.ENDTAXI == SmallDrillTarget
                        && t.ORDERINFO != null
                        && t.ORDERINFO.StartsWith(orderId + "-"))
                    .ToList();

                bool hasPendingHeader = item.PendingHeaderCount > 0;
                bool hasInProgressTask = tasks.Any(t => t.STATE == 0 || t.STATE == 1);
                bool hasAwaitingSwap = headers.Any(IsAbnormalAwaitingSwapHeader);

                if (hasPendingHeader)
                {
                    item.Repairable = false;
                    item.Reason = string.Format("仍有 {0} 个未完成托盘（STATE 0/1/2），不可自动结案", item.PendingHeaderCount);
                    result.UnrepairableDetails.Add(item);
                    continue;
                }

                if (hasInProgressTask)
                {
                    item.Repairable = false;
                    item.Reason = "仍有在途堆垛机任务（STATE 0/1），不可自动结案";
                    result.UnrepairableDetails.Add(item);
                    continue;
                }

                if (hasAwaitingSwap)
                {
                    item.Repairable = false;
                    item.Reason = "存在待换料异常托盘，不可自动结案";
                    result.UnrepairableDetails.Add(item);
                    continue;
                }

                string newStatus;
                string reason;
                if (item.DoneHeaderCount > 0 && item.CancelledHeaderCount == 0)
                {
                    newStatus = SmallDrillWorkOrderStateService.StatusCompleted;
                    reason = string.Format("所有 {0} 个托盘已装盘完成", item.DoneHeaderCount);
                }
                else if (item.CancelledHeaderCount > 0 && item.DoneHeaderCount == 0)
                {
                    newStatus = SmallDrillWorkOrderStateService.StatusCancelled;
                    reason = string.Format("所有 {0} 个托盘已取消", item.CancelledHeaderCount);
                }
                else if (item.CancelledHeaderCount > 0)
                {
                    newStatus = SmallDrillWorkOrderStateService.StatusCancelled;
                    reason = string.Format("已完成 {0}、已取消 {1}，无待处理托盘", item.DoneHeaderCount, item.CancelledHeaderCount);
                }
                else
                {
                    newStatus = SmallDrillWorkOrderStateService.StatusCancelled;
                    reason = "工单无任何出库单头，自动结案";
                }

                item.NewStatus = newStatus;
                item.Reason = reason;
                item.Repairable = true;
                result.RepairableCount++;
                result.Details.Add(item);

                if (dryRun)
                {
                    continue;
                }

                var stateSvc = new SmallDrillWorkOrderStateService(_db.Db);
                if (string.Equals(newStatus, SmallDrillWorkOrderStateService.StatusCompleted, StringComparison.OrdinalIgnoreCase))
                {
                    stateSvc.Complete(orderId, editor);
                }
                else
                {
                    stateSvc.Cancel(orderId, editor, "卡住工单自动诊断修复：" + reason);
                }

                result.RepairedCount++;
                LOGService.WriteOperateLogT(
                    string.Format("工单 {0} 自动修复：{1} -> {2}；原因：{3}", orderId, item.OldStatus, newStatus, reason),
                    "小钻工单-诊断工单状态",
                    ip ?? string.Empty);
            }

            result.UnrepairableCount = result.UnrepairableDetails.Count;
            result.Message = dryRun
                ? string.Format("诊断完成（预览）：检查 {0} 个进行中工单，可修复 {1} 个，不可修复 {2} 个",
                    result.TotalChecked, result.RepairableCount, result.UnrepairableCount)
                : string.Format("诊断完成：检查 {0} 个进行中工单，已修复 {1} 个，不可修复 {2} 个",
                    result.TotalChecked, result.RepairedCount, result.UnrepairableCount);

            return result;
        }
    }
}
