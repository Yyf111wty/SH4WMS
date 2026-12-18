using System;
using SqlSugar;

namespace TR.ORM.Model
{
    /// <summary>
    /// wms_base_device Entity Model（巷道/堆垛机设备，含待入库数与上限）
    /// </summary>
    public partial class wms_base_device
    {
        public wms_base_device() { }

        /// <summary>
        /// 
        /// </summary>
        [SugarColumn(IsPrimaryKey = true)]
        public string ID { get; set; }

        /// <summary>
        /// 设备类型：LANE
        /// </summary>
        public string DEVICETYPE { get; set; }

        /// <summary>
        /// 设备编码：巷道号 1~4（对应 wms_base_location.TUNNELNUM）
        /// </summary>
        public string DEVICECODE { get; set; }

        /// <summary>
        /// 设备名称
        /// </summary>
        public string DEVICENAME { get; set; }

        /// <summary>
        /// 关联编码：库区 ZONECODE
        /// </summary>
        public string RELATEDCODE { get; set; }

        /// <summary>
        /// 排序
        /// </summary>
        public int SORTNO { get; set; }

        /// <summary>
        /// 启用状态：1 启用 0 停用
        /// </summary>
        public int ENABLED { get; set; }

        /// <summary>
        /// 待入库数量：已分巷道、仍在入口线上的盒子数
        /// </summary>
        public int PENDINGINCOUNT { get; set; }

        /// <summary>
        /// 待入库上限：<=0 表示不限制
        /// </summary>
        public int PENDINGINLIMIT { get; set; }

        /// <summary>
        /// 站台号：返回给 WCS 的 laneone，如 1001~1004
        /// </summary>
        public string SITENO { get; set; }

        /// <summary>
        /// 备注
        /// </summary>
        public string REMARK { get; set; }

        /// <summary>
        /// 
        /// </summary>
        public string CREATOR { get; set; }

        /// <summary>
        /// 
        /// </summary>
        public DateTime CREATETIME { get; set; }

        /// <summary>
        /// 
        /// </summary>
        public string LASTEDITOR { get; set; }

        /// <summary>
        /// 
        /// </summary>
        public DateTime LASTEDITTIME { get; set; }
    }

    /// <summary>
    /// 设备类型常量（借鉴十厂 JCWMS WmsDeviceTypes，四厂只保留 LANE）
    /// </summary>
    public static class WmsDeviceTypes
    {
        public const string Lane = "LANE";

        /// <summary>单巷道待入库上限默认值</summary>
        public const int DefaultMaxPendingInCount = 9;

        private static int _maxPendingInCount = DefaultMaxPendingInCount;

        /// <summary>
        /// 运行时全局开关：int.MaxValue 表示不限制（测试期可放开）
        /// </summary>
        public static int MaxPendingInCount
        {
            get => _maxPendingInCount;
            set => _maxPendingInCount = value;
        }

        /// <summary>
        /// 巷道实际上限：全局放开或该巷配置<=0 时不限制，否则用该巷自身配置
        /// </summary>
        public static int EffectivePendingInLimit(int laneLimit)
            => MaxPendingInCount == int.MaxValue
                ? int.MaxValue
                : (laneLimit > 0 ? laneLimit : int.MaxValue);
    }
}
