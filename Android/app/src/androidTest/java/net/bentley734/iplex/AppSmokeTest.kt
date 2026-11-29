package net.bentley734.iplex

import android.content.Context
import android.graphics.Bitmap
import android.os.Bundle
import android.view.inputmethod.InputMethodManager
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextInput
import androidx.test.platform.app.InstrumentationRegistry
import java.io.File
import org.junit.Rule
import org.junit.Test
import org.junit.rules.ExternalResource

/** Offline checks run on phone and tablet emulators without a Plex account. */
class AppSmokeTest {
    @get:Rule(order = 0) val resetAppearance = object : ExternalResource() {
        override fun before() {
            // Reset before Activity/ViewModel creation; recreate retains ViewModels.
            // The disposable preview install's account data is never touched.
            val context = InstrumentationRegistry.getInstrumentation().targetContext
            check(context.getSharedPreferences("appearance", Context.MODE_PRIVATE).edit().clear().commit())
        }
    }
    @get:Rule(order = 1) val compose = createAndroidComposeRule<MainActivity>()

    @Test fun plexLandingHasLinkAction() {
        compose.onNodeWithText("Your library. Every screen.").assertIsDisplayed()
        compose.onNodeWithText("Connect Plex").assertIsDisplayed()
        screenshot("01-plex-landing")
    }

    @Test fun oledPersistsAcrossActivityRecreation() {
        compose.onNodeWithText("Settings", useUnmergedTree = false).performClick()
        compose.onNodeWithText("OLED", useUnmergedTree = false).performClick().assertIsSelected()
        compose.activityRule.scenario.recreate()
        compose.onNodeWithText("OLED", useUnmergedTree = false).assertIsSelected()
        compose.onNodeWithText("Pure black backgrounds, darker glass, and subtle edges.").assertIsDisplayed()
        check(compose.activity.getSharedPreferences("appearance", Context.MODE_PRIVATE).getBoolean("oled", false))
        screenshot("02-oled-settings")
    }

    @Test fun toolDriveCatalogWorksOfflineAndFilters() {
        compose.onNodeWithText("Tool Drive", useUnmergedTree = false).performClick()
        compose.onNodeWithText("Search concerts").performTextInput("Flemington")
        compose.waitUntil(15_000) { compose.onAllNodesWithText("Flemington Racecourse").fetchSemanticsNodes().isNotEmpty() }
        compose.onNodeWithText("Flemington Racecourse").assertIsDisplayed()
        compose.runOnUiThread {
            val activity = compose.activity
            val keyboard = activity.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
            keyboard.hideSoftInputFromWindow(activity.window.decorView.windowToken, 0)
        }
        compose.waitUntil(5_000) {
            var hidden = false
            compose.runOnUiThread {
                hidden = ViewCompat.getRootWindowInsets(compose.activity.window.decorView)
                    ?.isVisible(WindowInsetsCompat.Type.ime()) != true
            }
            hidden
        }
        screenshot("03-tool-drive-filtered")
    }

    private fun screenshot(name: String) {
        compose.waitForIdle()
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val externalFiles = checkNotNull(instrumentation.targetContext.getExternalFilesDir(null))
        val directory = File(externalFiles, "smoke-screenshots")
        check(directory.isDirectory || directory.mkdirs())
        val output = File(directory, "$name.png")
        val image = checkNotNull(instrumentation.uiAutomation.takeScreenshot())
        try {
            output.outputStream().use { stream -> check(image.compress(Bitmap.CompressFormat.PNG, 100, stream)) }
        } finally {
            image.recycle()
        }
        // AGP can copy this result before uninstalling the target APK. The CI
        // script also pulls the app-scoped folder before stopping the emulator.
        instrumentation.sendStatus(2, Bundle().apply {
            putString("additionalTestOutputFile_$name", output.absolutePath)
        })
    }
}
