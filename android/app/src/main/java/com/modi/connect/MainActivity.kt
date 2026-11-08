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

import android.os.Bundle
import android.view.KeyEvent
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.lifecycle.lifecycleScope
import com.modi.connect.ui.contracts.IClientUiBackend
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

/** Native entry borrows the process backend and mounts a public UI surface. No layouts or link logic. */
class MainActivity : ComponentActivity() {
    private var runtime: IClientUiBackend? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        val process = application as MoDiApplication
        lifecycleScope.launch {
            try {
                val surface = process.mountUi()
                runtime = process.uiBackend
                setContent { surface.Content() }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (error: Exception) {
                android.util.Log.e("UiHost", "UI mount failed; backend remains process-owned", error)
                finish()
            }
        }
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent?): Boolean = when (keyCode) {
        KeyEvent.KEYCODE_VOLUME_UP -> runtime?.adjustStreamVolumeUp() == true || super.onKeyDown(keyCode, event)
        KeyEvent.KEYCODE_VOLUME_DOWN -> runtime?.adjustStreamVolumeDown() == true || super.onKeyDown(keyCode, event)
        else -> super.onKeyDown(keyCode, event)
    }
}