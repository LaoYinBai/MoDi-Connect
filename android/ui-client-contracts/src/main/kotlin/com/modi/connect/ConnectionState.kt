/*
 * MoDi Connect - Cross-device interconnection protocol
 * Copyright (C) 2026 Silvite
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */
package com.modi.connect

/**
 * 连接状态枚举 — 用户可见的连接过程
 *
 * 与 AudioPipeline.streaming 是两套独立维度：
 * streaming 是内部生命周期标志，这里是 UI 观测层
 * 两套并存，互不取代
 *
 * ## 迁移规则
 *   IDLE ──→ SEARCHING ──→ FOUND ──→ CONNECTING ──→ CONNECTED ──→ STREAMING
 *     ↑         ↑                                            ↓            ↓
 *     │         └────────────────────────────────── RECONNECTING ─────────┘
 *     │                                                       ↓
 *     └──────────────── DISCONNECTED ←──────────────────────┘
 *
 *   ERROR ← 任意状态（除 DISCONNECTED 外）
 *   DISCONNECTED ← 任意状态
 */
enum class ConnectionState(val code: Int) {
    IDLE(0),           // 初始就绪，等待用户操作
    DISCONNECTED(1),   // 连接中断（物理断开 / 用户终止）
    SEARCHING(2),      // 正在扫描局域网设备
    FOUND(3),          // 发现电脑
    CONNECTING(4),     // 正在握手连接
    CONNECTED(5),      // 握手成功
    STREAMING(6),      // 音频正在传输中
    RECONNECTING(7),   // 连接恢复中
    ERROR(8);          // 确定性错误（端口绑定失败等）

    /** 中文 UI 标签映射 */
    fun toChineseLabel(): String = when (this) {
        IDLE -> "就绪"
        DISCONNECTED -> "未连接"
        SEARCHING -> "正在寻找电脑"
        FOUND -> "已发现设备"
        CONNECTING -> "正在连接"
        CONNECTED -> "已连接"
        STREAMING -> "音频传输中"
        RECONNECTING -> "连接恢复中"
        ERROR -> "连接失败"
    }
}
