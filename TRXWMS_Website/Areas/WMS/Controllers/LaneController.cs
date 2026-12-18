using Newtonsoft.Json.Linq;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection.Emit;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using TR.ORM;
using TRXWMS.BILL.DAL;

namespace TRXWMS_Website.Areas.WMS.Controllers
{
    public class LaneController : Controller
    {
        public static DbContext dbcontext = new DbContext();
        // GET: WMS/Lane
        public ActionResult Index()
        {
            return View();
        }

        public JsonResult GetLane()
        {
            // 以设备表为准（含待入库数/上限/启用状态），与 LYgetlane 使用同一份数据
            string sql = @"
                SELECT DEVICECODE                AS lane,
                       IFNULL(DEVICENAME,'')     AS deviceName,
                       ENABLED                   AS enabled,
                       PENDINGINCOUNT            AS pendingInCount,
                       PENDINGINLIMIT            AS pendingInLimit
                FROM wms_base_device
                WHERE DEVICETYPE = 'LANE'
                ORDER BY SORTNO, CAST(DEVICECODE AS UNSIGNED)";

            var list = new List<object>();
            BuildLaneList(sql, list);

            // 兜底：设备表未初始化时用库位表返回，避免页面空白
            if (list.Count == 0)
            {
                sql = @"
                    SELECT CAST(TUNNELNUM AS CHAR) lane, '' deviceName, MIN(ENABLED) enabled,
                           0 pendingInCount, 0 pendingInLimit
                    FROM wms_base_location
                    GROUP BY TUNNELNUM
                    ORDER BY TUNNELNUM";
                BuildLaneList(sql, list);
            }

            return Json(new
            {
                success = true,
                data = list
            }, JsonRequestBehavior.AllowGet);
        }

        private void BuildLaneList(string sql, List<object> list)
        {
            var dt = dbcontext.Db.Ado.GetDataTable(sql, new List<SugarParameter>());
            if (dt == null) return;
            foreach (System.Data.DataRow row in dt.Rows)
            {
                list.Add(new
                {
                    lane = row["lane"]?.ToString(),
                    deviceName = row["deviceName"]?.ToString(),
                    enabled = Convert.ToInt32(row["enabled"]),
                    pendingInCount = Convert.ToInt32(row["pendingInCount"]),
                    pendingInLimit = Convert.ToInt32(row["pendingInLimit"])
                });
            }
        }

        [HttpPost]
        public async Task<JsonResult> updateLaneState(string lane, int enabled)
        {

            try
            {
                Console.WriteLine("开始执行，修改巷道状态");
                HttpClient client = new HttpClient();
                int enabled1 = enabled == 1 ? 0 : 1;


                string url = $"http://172.20.63.181:9902/api/wcs/WMSToWcsLangEnable" + $"?wmsLangNum={lane}&wmsLangEnabled={enabled1}";

                string json = await client.GetStringAsync(url);

                //string result2 = await response.Content.ReadAsStringAsync();
                JObject obj = JObject.Parse(json);

                bool success = obj["IsSuccess"]?.Value<bool>() ?? false;
                Console.WriteLine("调用WCS接口，反馈："+ success);
                if (!success)
                {
                    return Json(new
                    {
                        success = false,
                        message = "WCS返回失败"
                    });
                    throw new Exception(
                        $"接口WCS调用失败:{json},返回:{obj}");
                }
                Console.WriteLine("调用WCS接口成功，开始修改数据库状态");
                string sql = "UPDATE wms_base_location SET ENABLED=@enabled WHERE TUNNELNUM=@Lane";
                int rows = SqlSugarClientFactory.ExecuteWithoutRequestSynchronizationContext(() =>
                    dbcontext.Db.Ado.ExecuteCommand(sql, new List<SugarParameter>()
                    {
                        new SugarParameter("@enabled", enabled),
                        new SugarParameter("@Lane", lane),
                    }));
                // 同步设备表启用状态（LYgetlane 读设备表，必须一并更新）
                string sqlDevice = "UPDATE wms_base_device SET ENABLED=@enabled, LASTEDITOR='admin', LASTEDITTIME=NOW() WHERE DEVICETYPE='LANE' AND DEVICECODE=@Lane";
                SqlSugarClientFactory.ExecuteWithoutRequestSynchronizationContext(() =>
                    dbcontext.Db.Ado.ExecuteCommand(sqlDevice, new List<SugarParameter>()
                    {
                        new SugarParameter("@enabled", enabled),
                        new SugarParameter("@Lane", lane),
                    }));

                Console.WriteLine($"修改数据库状态成功，影响行数：{rows}");
                bool result = rows > 0 ? true : false;
                return Json(new
                {
                    success = result,
                    message = result ? "成功" : "失败"
                });
            }
            catch (Exception ex)
            {

                return Json(new
                {
                    success = false,
                    message = ex.Message
                });

            }

        }

        /// <summary>
        /// 校正巷道待入库数（人工纠偏，绝对值覆盖）。校验范围 0..该巷待入库上限（上限为0表示不限制，按9999）
        /// </summary>
        [HttpPost]
        public JsonResult UpdateLanePendingIn(string lane, int pendingInCount)
        {
            try
            {
                var dt = dbcontext.Db.Ado.GetDataTable(
                    "SELECT PENDINGINLIMIT FROM wms_base_device WHERE DEVICETYPE='LANE' AND DEVICECODE=@Lane",
                    new List<SugarParameter>() { new SugarParameter("@Lane", lane) });
                if (dt == null || dt.Rows.Count == 0)
                    return Json(new { success = false, message = "未找到对应巷道" });

                int limit = Convert.ToInt32(dt.Rows[0]["PENDINGINLIMIT"]);
                int max = limit > 0 ? limit : 9999;
                if (pendingInCount < 0 || pendingInCount > max)
                    return Json(new { success = false, message = "待入库数须为 0–" + max });

                int rows = dbcontext.Db.Ado.ExecuteCommand(
                    "UPDATE wms_base_device SET PENDINGINCOUNT=@count, LASTEDITOR='admin', LASTEDITTIME=NOW() WHERE DEVICETYPE='LANE' AND DEVICECODE=@Lane",
                    new List<SugarParameter>()
                    {
                        new SugarParameter("@count", pendingInCount),
                        new SugarParameter("@Lane", lane)
                    });
                return Json(new { success = rows > 0, message = rows > 0 ? "待入库数已更新" : "更新失败" });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }

        /// <summary>
        /// 修改巷道待入库上限（0 表示不限制）
        /// </summary>
        [HttpPost]
        public JsonResult UpdateLanePendingInLimit(string lane, int pendingInLimit)
        {
            try
            {
                if (pendingInLimit < 0 || pendingInLimit > 9999)
                    return Json(new { success = false, message = "待入库上限须为 0–9999（0 表示不限制）" });

                int rows = dbcontext.Db.Ado.ExecuteCommand(
                    "UPDATE wms_base_device SET PENDINGINLIMIT=@limit, LASTEDITOR='admin', LASTEDITTIME=NOW() WHERE DEVICETYPE='LANE' AND DEVICECODE=@Lane",
                    new List<SugarParameter>()
                    {
                        new SugarParameter("@limit", pendingInLimit),
                        new SugarParameter("@Lane", lane)
                    });
                return Json(new { success = rows > 0, message = rows > 0 ? "待入库上限已更新" : "更新失败" });
            }
            catch (Exception ex)
            {
                return Json(new { success = false, message = ex.Message });
            }
        }
    }
}