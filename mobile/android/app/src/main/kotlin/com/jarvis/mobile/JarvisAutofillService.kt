package com.jarvis.mobile

import android.app.PendingIntent
import android.app.assist.AssistStructure
import android.app.assist.AssistStructure.ViewNode
import android.content.pm.ApplicationInfo
import android.content.Context
import android.os.Build
import android.os.CancellationSignal
import android.service.autofill.AutofillService
import android.service.autofill.Dataset
import android.service.autofill.FillCallback
import android.service.autofill.FillRequest
import android.service.autofill.FillResponse
import android.service.autofill.InlinePresentation
import android.service.autofill.SaveCallback
import android.service.autofill.SaveInfo
import android.service.autofill.SaveRequest
import android.text.InputType
import android.util.Log
import android.view.View
import android.view.autofill.AutofillId
import android.view.autofill.AutofillValue
import android.view.inputmethod.InlineSuggestionsRequest
import android.widget.RemoteViews
import androidx.annotation.RequiresApi
import androidx.autofill.inline.UiVersions
import androidx.autofill.inline.v1.InlineSuggestionUi
import java.io.File

/**
 * Android autofill from what JARVIS remembers of past forms: name, email, phone, city and the
 * like, in any app or web form. Suggestions come from the phone's synced Profile/form-memory.json, so
 * they work offline; "Fill this form with Jarvis" also asks the vault's brain on the PC (never a cloud
 * model) through the sheet, and answers the user sends are learned back. Values reach the other app
 * only when the user picks them. Passwords, codes and card fields are never touched.
 */
@RequiresApi(Build.VERSION_CODES.O)
class JarvisAutofillService : AutofillService() {
    /** A text field on the other app's screen: what it's called, what Jarvis remembers for it, what's in it. */
    class Field(val id: AutofillId, val labels: List<String>, val suggestions: List<String>, val value: String?) {
        val label get() = labels.first()
    }

    override fun onFillRequest(request: FillRequest, cancellationSignal: CancellationSignal, callback: FillCallback) {
        val response = try {
            val structure = request.fillContexts.last().structure
            if (structure.activityComponent.packageName == packageName) null
            else {
                val memory = memory(this)
                val inline = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) request.inlineSuggestionsRequest else null
                val fields = fieldsOf(structure, memory)
                // Only when the box being typed in is one Jarvis can help with: a search box, an
                // address bar or a chat box gets nothing, so the keyboard keeps its own strip
                // (clipboard, words) there.
                val focused = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) request.fillContexts.last().focusedId else null
                if (focused != null && fields.none { it.id == focused }) null
                else responseFor(fields, titleOf(structure), inline, focused)
            }
        } catch (e: Exception) {
            Log.w(TAG, "autofill skipped", e) // never break the other app's form
            null
        }
        callback.onSuccess(response)
    }

    /**
     * The user tapped Save on Android's "Save to Jarvis?" after sending a form: what they typed is
     * learned (Android 9+, through the Jarvis sheet, which writes it to the vault on the PC).
     */
    override fun onSaveRequest(request: SaveRequest, callback: SaveCallback) {
        val sheet = try {
            val structure = request.fillContexts.last().structure
            val answers = fieldsOf(structure, FormMemory.parse(null))
                .mapNotNull { field ->
                    val value = field.value?.trim()?.takeIf { it.isNotEmpty() && '\n' !in it && it.length <= 120 } ?: return@mapNotNull null
                    // The first name this value can be a value of: a birthday in a phone-keypad box isn't a "phone".
                    field.labels.firstOrNull { FormMemory.fits(it, value) }?.let { it to value }
                }
            if (answers.isEmpty() || Build.VERSION.SDK_INT < Build.VERSION_CODES.P) null
            else AutofillSheetActivity.save(this, titleOf(structure), answers)
        } catch (e: Exception) {
            Log.w(TAG, "save skipped", e)
            null
        }
        if (sheet != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) callback.onSuccess(sheet) else callback.onSuccess()
    }

    private fun fieldsOf(structure: AssistStructure, memory: FormMemory): List<Field> {
        val fields = LinkedHashMap<AutofillId, Field>()
        val debug = applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE != 0
        fun visit(node: ViewNode) {
            val id = node.autofillId
            if (debug && id != null && node.autofillType != View.AUTOFILL_TYPE_NONE) {
                Log.i(TAG, "node class=${node.className} type=${node.autofillType} input=${node.inputType} hint=${node.hint != null} " +
                    "desc=${node.contentDescription != null} idEntry=${node.idEntry} hints=${node.autofillHints?.toList()} html=${node.htmlInfo?.tag} text=${node.text?.length}")
            }
            if (id != null && node.autofillType == View.AUTOFILL_TYPE_TEXT && !isSecret(node) && !isNotAFormField(node)) {
                val labels = labelsOf(node)
                val found = labels.firstNotNullOfOrNull { label -> memory.suggestions(label).takeIf { it.isNotEmpty() } }.orEmpty()
                if (labels.isNotEmpty()) fields[id] = Field(id, labels, found, node.autofillValue?.takeIf { it.isText }?.textValue?.toString())
                // Debug builds: what each field is called and whether memory knew it (never the values).
                if (debug) Log.i(TAG, "field labels=$labels html=${node.htmlInfo?.attributes?.filter { it.first != "value" }?.map { "${it.first}=${it.second}" }} suggestions=${found.size}")
            }
            for (i in 0 until node.childCount) visit(node.getChildAt(i))
        }
        for (i in 0 until structure.windowNodeCount) visit(structure.getWindowNodeAt(i).rootViewNode)
        return fields.values.toList()
    }

    /**
     * On a form (two or more named fields): "Fill this form with Jarvis" first, which opens the sheet
     * that also asks the vault's brain about fields memory doesn't know, and a Save prompt when the
     * form is sent. Then, on any field Jarvis remembers: its best value (filling every remembered
     * field at once) and up to two alternatives for that field alone.
     */
    private fun responseFor(fields: List<Field>, title: String, inline: Any? = null, focused: AutofillId? = null): FillResponse? {
        val chips = Chips(this, inline)
        val known = fields.filter { it.suggestions.isNotEmpty() }
        // A form asks about the person: at least two boxes for personal details (name, email, phone…)
        // or that Jarvis remembers. Two random boxes (a login, a search plus a filter) are not one.
        val isForm = fields.count { it.suggestions.isNotEmpty() || it.labels.any(FormMemory::isPersonalField) } >= 2
        if (known.isEmpty() && !isForm) return null
        // The box being typed in has nothing Jarvis knows and the page isn't a form: stay out of the way.
        if (!isForm && focused != null && known.none { it.id == focused }) return null
        val response = FillResponse.Builder()
        if (isForm) {
            val sheet = Dataset.Builder()
            val label = "\u2726  Fill this form with Jarvis"
            fields.forEach { chips.set(sheet, it.id, null, label) }
            sheet.setAuthentication(AutofillSheetActivity.fill(this, title, fields))
            response.addDataset(sheet.build())
            chips.next()
            val ids = fields.map { it.id }.toTypedArray()
            val save = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O_MR1) SaveInfo.Builder(SaveInfo.SAVE_DATA_TYPE_GENERIC).setOptionalIds(ids)
            else SaveInfo.Builder(SaveInfo.SAVE_DATA_TYPE_GENERIC, arrayOf(ids[0])).setOptionalIds(ids.drop(1).toTypedArray())
            response.setSaveInfo(save.setFlags(SaveInfo.FLAG_SAVE_ON_ALL_VIEWS_INVISIBLE).build())
        }
        if (known.isNotEmpty()) {
            val all = Dataset.Builder()
            for (field in known) {
                chips.set(all, field.id, AutofillValue.forText(field.suggestions[0]), if (known.size > 1) "${field.suggestions[0]}  \u00b7  fill all" else field.suggestions[0])
            }
            response.addDataset(all.build())
            chips.next()
            for (field in known) {
                for (value in field.suggestions.drop(1).take(MAX_ALTERNATIVES)) {
                    if (!chips.room()) break
                    val one = Dataset.Builder()
                    chips.set(one, field.id, AutofillValue.forText(value), value)
                    response.addDataset(one.build())
                    chips.next()
                }
            }
        }
        return response.build()
    }

    private fun row(text: String) = row(this, text)

    /** The website, or the app's name: what the form is remembered under. */
    private fun titleOf(structure: AssistStructure): String {
        fun domain(node: ViewNode): String? = node.webDomain ?: (0 until node.childCount).firstNotNullOfOrNull { domain(node.getChildAt(it)) }
        return (0 until structure.windowNodeCount).firstNotNullOfOrNull { domain(structure.getWindowNodeAt(it).rootViewNode) }
            ?: runCatching { packageManager.getApplicationLabel(packageManager.getApplicationInfo(structure.activityComponent.packageName, 0)).toString() }
                .getOrDefault(structure.activityComponent.packageName)
    }

    companion object {
        private const val TAG = "JarvisAutofill"
        private const val MAX_ALTERNATIVES = 2

        fun row(context: Context, text: String) = RemoteViews(context.packageName, android.R.layout.simple_list_item_1).apply {
            setTextViewText(android.R.id.text1, text)
        }

        /** The synced Profile folder in the mirror Flutter keeps (path_provider's documents dir is app_flutter/). */
        private fun profileDir(context: Context) = File(context.getDir("flutter", Context.MODE_PRIVATE), "jarvis_mirror/Profile")

        /**
         * Everything the phone can answer by itself, from its synced copy of the vault: the form
         * memory, plus facts in the Profile notes. Read per request (a few small files) so a sync
         * shows up at once.
         */
        fun memory(context: Context): FormMemory {
            val profile = profileDir(context)
            val notes = profile.listFiles { file -> file.isFile && file.extension == "md" && file.name != "hunches.md" }.orEmpty().sortedBy { it.name }
            // One file per person in the user's life (mother.md, rahul.md): "Mother's name" is answered there.
            val people = File(profile, "people").listFiles { file -> file.isFile && file.extension == "md" }.orEmpty().sortedBy { it.name }
            // Overlay what was learned while the PC was away, so the phone offers it right now.
            return FormMemory.parse(FormOutbox.fold(context, File(profile, "form-memory.json").takeIf { it.isFile }?.readText()).first)
                .withFacts(notes.flatMap { FormMemory.facts(it.readText()) } +
                    people.flatMap { FormMemory.personFacts(it.nameWithoutExtension, it.readText()) } +
                    ProfileJson.facts(File(profile, "profile.json").takeIf { it.isFile }?.readText()))
        }

        /** Android's own hints and HTML autocomplete tokens, in the memory's words. */
        private val HINTS = mapOf(
            "emailAddress" to "email", "email" to "email",
            "name" to "name", "personName" to "name",
            "personGivenName" to "first name", "given-name" to "first name",
            "personFamilyName" to "last name", "family-name" to "last name",
            "phone" to "phone", "phoneNumber" to "phone", "phoneNational" to "phone", "tel" to "phone", "tel-national" to "phone",
            "postalAddress" to "address", "streetAddress" to "address", "street-address" to "address", "address-line1" to "address",
            "addressLocality" to "city", "address-level2" to "city",
            "addressCountry" to "country", "country" to "country", "country-name" to "country",
            "birthDateFull" to "birth date", "bday" to "birth date",
            "url" to "portfolio",
            // Chrome's own guesses (its "ua-autofill-hints" attribute).
            "NAME_FULL" to "name", "NAME_FIRST" to "first name", "NAME_LAST" to "last name", "EMAIL_ADDRESS" to "email",
            "PHONE_HOME_WHOLE_NUMBER" to "phone", "PHONE_HOME_CITY_AND_NUMBER" to "phone", "ADDRESS_HOME_STREET_ADDRESS" to "address",
            "ADDRESS_HOME_LINE1" to "address", "ADDRESS_HOME_CITY" to "city", "ADDRESS_HOME_COUNTRY" to "country",
        )

        private val PASSWORD_TYPES = setOf(
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD,
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_WEB_PASSWORD,
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD,
            InputType.TYPE_CLASS_NUMBER or InputType.TYPE_NUMBER_VARIATION_PASSWORD,
        )

        /** Box names that mean "search", "address bar" or "message": typing there is never a form. */
        private val NOT_FORM_WORDS = Regex(
            "search|query|url_bar|urlbar|omnibox|location_bar|address_bar|find_in_page|compose|message|chat|comment|reply|caption|note_text|edit_note",
            RegexOption.IGNORE_CASE,
        )

        /**
         * Search boxes, browser address bars, and message boxes (chat apps, comments): Jarvis has
         * nothing to fill there, and answering them would take the keyboard's strip (clipboard
         * paste, word suggestions) for nothing.
         */
        private fun isNotAFormField(node: ViewNode): Boolean {
            val html = node.htmlInfo?.attributes.orEmpty().associate { it.first.lowercase() to it.second.orEmpty().lowercase() }
            val variation = node.inputType and InputType.TYPE_MASK_VARIATION
            val textClass = node.inputType and InputType.TYPE_MASK_CLASS == InputType.TYPE_CLASS_TEXT
            if (textClass && variation == InputType.TYPE_TEXT_VARIATION_URI) return true
            if (textClass && variation in setOf(InputType.TYPE_TEXT_VARIATION_SHORT_MESSAGE, InputType.TYPE_TEXT_VARIATION_LONG_MESSAGE)) return true
            if (html["type"] in setOf("search", "url") || html["role"] == "searchbox" || html["inputmode"] == "search") return true
            // A native app's multi-line box is a message or a note, not a form field (web forms' textareas still count).
            if (node.htmlInfo == null && textClass && node.inputType and InputType.TYPE_TEXT_FLAG_MULTI_LINE != 0) return true
            val names = listOfNotNull(node.idEntry, node.hint, node.contentDescription?.toString(), html["name"], html["id"], html["placeholder"], html["aria-label"])
            return names.any { NOT_FORM_WORDS.containsMatchIn(it) }
        }

        /** Passwords, one-time codes, PINs and card fields. */
        private fun isSecret(node: ViewNode): Boolean {
            val html = node.htmlInfo?.attributes.orEmpty().associate { it.first.lowercase() to it.second.orEmpty().lowercase() }
            val hints = (node.autofillHints.orEmpty().toList() + listOfNotNull(html["autocomplete"], html["ua-autofill-hints"]))
                .flatMap { it.lowercase().split(' ', ',') }
            return (node.inputType and (InputType.TYPE_MASK_CLASS or InputType.TYPE_MASK_VARIATION)) in PASSWORD_TYPES ||
                html["type"] == "password" ||
                hints.any { it.contains("password") || it.contains("creditcard") || it.contains("otp") || it.startsWith("cc-") || it.startsWith("credit_card") || it in setOf("one-time-code", "pin", "cvc") }
        }

        /**
         * What the field is called, most reliable first: hints, then the web page's words, then what
         * kind of text it takes (an email or phone box), then the app's own names. Placeholders that
         * say nothing ("Your answer" on Google Forms) don't count.
         */
        private fun labelsOf(node: ViewNode): List<String> {
            val html = node.htmlInfo?.attributes.orEmpty().associate { it.first.lowercase() to it.second.orEmpty() }
            val hints = node.autofillHints.orEmpty().toList() +
                listOfNotNull(html["autocomplete"], html["ua-autofill-hints"], html["computed-autofill-hints"]).flatMap { it.split(' ', ',') }
            // The field's own words beat the keyboard kind: apps give any numeric box (a birthday) a phone keypad.
            return (hints.mapNotNull { HINTS[it] } +
                listOfNotNull(html["label"], html["aria-label"], html["placeholder"], html["name"], html["id"]) +
                listOfNotNull(node.hint, node.idEntry, node.contentDescription?.toString()) +
                listOfNotNull(KINDS[html["type"]?.lowercase()], kindOf(node.inputType)))
                .map { it.replace(CAMEL, "$1 $2").trim() }
                .filter { it.isNotBlank() && it.lowercase() !in SAYS_NOTHING }
                .distinct()
        }

        private val SAYS_NOTHING = setOf(
            "your answer", "enter your answer", "type your answer", "your response", "answer", "short answer text",
            "long answer text", "type here", "enter text", "text", "input", "field",
        )

        /** The web page's input type, in the memory's words. */
        private val KINDS = mapOf("email" to "email", "tel" to "phone")

        /** An app's text box kind, in the memory's words. */
        private fun kindOf(inputType: Int): String? = when (inputType and (InputType.TYPE_MASK_CLASS or InputType.TYPE_MASK_VARIATION)) {
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_EMAIL_ADDRESS,
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_WEB_EMAIL_ADDRESS -> "email"
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PERSON_NAME -> "name"
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_POSTAL_ADDRESS -> "address"
            else -> if (inputType and InputType.TYPE_MASK_CLASS == InputType.TYPE_CLASS_PHONE) "phone" else null
        }

        private val CAMEL = Regex("([a-z])([A-Z])")
    }
}

/**
 * Suggestions as chips in the keyboard's strip (Android 11+, when the keyboard asks for them: Gboard
 * does), alongside the classic dropdown row for keyboards that don't. Each dataset gets the next of
 * the keyboard's presentation specs, up to the number of chips it said it can show.
 */
private class Chips(private val context: android.content.Context, request: Any?) {
    private val inline = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) request as? InlineSuggestionsRequest else null
    private var shown = 0

    fun room(): Boolean = inline == null || shown < inline.maxSuggestionCount

    fun next() {
        shown++
    }

    fun set(dataset: Dataset.Builder, id: AutofillId, value: AutofillValue?, text: String) {
        val chip = presentation(text)
        @Suppress("DEPRECATION")
        if (chip != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) dataset.setValue(id, value, JarvisAutofillService.row(context, text), chip)
        else dataset.setValue(id, value, JarvisAutofillService.row(context, text))
    }

    private fun presentation(text: String): InlinePresentation? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) return null
        val request = inline ?: return null
        val specs = request.inlinePresentationSpecs
        if (specs.isEmpty() || shown >= request.maxSuggestionCount) return null
        val spec = specs[minOf(shown, specs.size - 1)]
        if (!UiVersions.getVersions(spec.style).contains(UiVersions.INLINE_UI_VERSION_1)) return null
        // Long-pressing a chip shows where it came from: Jarvis's own settings.
        val attribution = PendingIntent.getActivity(context, 0, android.content.Intent(context, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val content = InlineSuggestionUi.newContentBuilder(attribution).setTitle(text).setContentDescription("Jarvis: $text").build()
        return InlinePresentation(content.slice, spec, false)
    }
}
