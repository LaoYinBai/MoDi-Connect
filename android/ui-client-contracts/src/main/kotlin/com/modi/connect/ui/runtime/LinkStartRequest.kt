package com.modi.connect.ui.runtime

import com.modi.connect.ui.model.LinkChoice

/** UI request correlation only; never Session authentication or wire admission. */
data class LinkStartRequest(val choice: LinkChoice, val generation: Long)
