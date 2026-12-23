package net.bentley734.iplex

internal data class WatchCommand(val path: String, val method: String, val values: Map<String, String>) {
    companion object {
        private const val LIBRARY = "com.plexapp.plugins.library"
        fun report(id: String, duration: Long, state: String, time: Long): WatchCommand {
            require(PlexJson.numericId.matches(id))
            if (state == "ended") return WatchCommand("/:/scrobble", "GET", mapOf("identifier" to LIBRARY, "key" to id))
            require(state in setOf("playing", "paused", "stopped"))
            val fields = mutableMapOf("ratingKey" to id, "key" to "/library/metadata/$id", "identifier" to LIBRARY,
                "state" to state, "time" to time.coerceAtLeast(0).toString())
            if (duration > 0) fields["duration"] = duration.toString()
            return WatchCommand("/:/timeline", "POST", fields)
        }
        fun dismiss(id: String): WatchCommand {
            require(PlexJson.numericId.matches(id))
            return WatchCommand("/actions/removeFromContinueWatching", "PUT", mapOf("ratingKey" to id))
        }
    }
}

internal fun resumeOffset(time: Long, duration: Long): Long =
    if (time >= 5000L && (duration <= 0L || time < duration)) time else 0L
