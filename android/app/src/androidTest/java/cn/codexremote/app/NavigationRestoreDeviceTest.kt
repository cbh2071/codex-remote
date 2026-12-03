package cn.codexremote.app

import android.content.Intent
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.flow.update
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Rule
import org.junit.Test

class NavigationRestoreDeviceTest {
    @get:Rule val ui = createAndroidComposeRule<MainActivity>()

    @Test fun recreatesTheSelectedChatWhenItsTranscriptMustBeLoadedAgain() {
        val repo = (ui.activity.application as RemoteApplication).repository
        val host = Host("navigation-test-pc", "导航测试电脑", "", "", "", "", followed = false)
        val key = ThreadKey(host.id, "navigation-test-thread")
        fun snapshot(text: String) = JSONObject().put("instanceId", "fixture").put("threadId", key.threadId)
            .put("messages", JSONArray().put(JSONObject().put("id", "example").put("kind", "userMessage").put("text", text)))
        try {
            ui.runOnIdle {
                repo.states.update { it + (host.id to HostState(host)) }
                repo.histories.update { it + (key to snapshot("第一次读取的正文")) }
            }
            ui.runOnIdle {
                val intent = Intent().putExtra("hostId", host.id).putExtra("threadId", key.threadId)
                InstrumentationRegistry.getInstrumentation().callActivityOnNewIntent(ui.activity, intent)
            }
            ui.onNodeWithText("第一次读取的正文").assertIsDisplayed()
            ui.runOnIdle { repo.histories.update { it - key } }
            ui.activityRule.scenario.recreate()

            ui.onNodeWithText(host.name).assertIsDisplayed()
            ui.onNodeWithContentDescription("项目文件与关联会话").assertIsDisplayed()
            ui.onNodeWithText("正在读取原桌面会话…").assertIsDisplayed()
            ui.onNodeWithText("第一次读取的正文").assertDoesNotExist()
            ui.runOnIdle { repo.histories.update { it + (key to snapshot("重新读取的正文")) } }
            ui.onNodeWithText("重新读取的正文").assertIsDisplayed()

            ui.runOnIdle { repo.states.update { it - host.id } }
            ui.onNodeWithText("codex随行").assertIsDisplayed()
            ui.onNodeWithContentDescription("项目文件与关联会话").assertDoesNotExist()
        } finally {
            ui.runOnIdle {
                repo.states.update { it - host.id }
                repo.histories.update { it - key }
            }
        }
    }
}
