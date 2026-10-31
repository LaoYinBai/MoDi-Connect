package com.modi.connect.ui.contracts

import com.modi.connect.ui.model.PluginCatalogUiState
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

/** Borrowed read-only presentation. Does not grant package execution or installation approval. */
interface IPluginCatalogView {
    val snapshots: StateFlow<PluginCatalogUiState>
}
internal object UnavailablePluginCatalogView : IPluginCatalogView {
    override val snapshots = MutableStateFlow(PluginCatalogUiState()).asStateFlow()
}
