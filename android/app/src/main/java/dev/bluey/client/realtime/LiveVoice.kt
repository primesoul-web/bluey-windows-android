package dev.bluey.client.realtime

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import java.util.concurrent.ConcurrentLinkedQueue
import kotlin.math.sqrt

/**
 * A live session with the Gemini Live API, running on the phone. Once he's awake the
 * mic is on the whole time, so everything you say becomes context, but he stays quiet
 * until you hold the screen and ask — manual activity detection means the server only
 * answers when the phone signals the end of a held question. He never talks out loud:
 * the model's output transcription becomes his text bubble, with a little cartoon chirp
 * here. Tools (look at the screen, point) run on the PC. Full port of
 * <c>iOS/Sources/LiveVoice.swift</c> on the Gemini Live API (D11).
 */
class LiveVoice(
    private val scope: CoroutineScope,
    private val makeTransport: () -> RealtimeTransport,
    val recorder: ChunkRecorder = ChunkRecorder(),
    private val mic: MicSource,
    private val chirps: ChirpSink,
    private val volumePersistence: VolumePersistence = VolumePersistence.None,
    private val requestMicPermission: (granted: (Boolean) -> Unit) -> Unit = { it(true) },
    private val nowMs: () -> Long = { System.currentTimeMillis() },
) {
    enum class State { Asleep, Waking, Listening, Asking, Thinking, Speaking }

    /** Where the chirp volume lives between launches (UserDefaults "volume" in the original). */
    interface VolumePersistence {
        fun get(): Double
        fun set(value: Double)

        companion object {
            val None = object : VolumePersistence {
                private var stored = 1.0
                override fun get() = stored
                override fun set(value: Double) {
                    stored = value
                }
            }
        }
    }

    var state: State = State.Asleep
        private set

    /** Asks the PC for a short-lived token, and the model it was minted for.
     * Calls back with a null token on failure; `error` carries the user-facing reason
     * ([NO_PC] when the PC couldn't be reached, the PC's mint message otherwise). */
    var requestToken: ((callback: (token: String?, model: String?, error: String?) -> Unit) -> Unit)? = null

    /** Runs a tool on the PC: (name, JSON arguments) → (output text, optional JPEG base64). */
    var runTool: ((name: String, arguments: String, done: (output: String, image: String?) -> Unit) -> Unit)? = null

    /** What he's saying, as it streams in. `done` is true when the reply finished. */
    var onCaption: ((text: String, done: Boolean) -> Unit)? = null
    var onStateChange: ((State) -> Unit)? = null

    /** A session couldn't start or was lost — the reason, shown on the phone itself
     * (port addition: the original had no phone-side error surface, so failures on
     * mDNS-blind networks looked like silence). */
    var onSessionError: ((message: String) -> Unit)? = null

    /** For the saved transcript: a session started or ended, something you said, his replies. */
    var onSessionStart: (() -> Unit)? = null
    var onSessionEnd: (() -> Unit)? = null
    var onUserTurn: ((itemID: String, asked: Boolean) -> Unit)? = null
    var onUserWords: ((itemID: String, text: String, asked: Boolean) -> Unit)? = null
    var onReply: ((text: String) -> Unit)? = null
    var onReport: ((text: String) -> Unit)? = null

    /** Recent transcript, handed to a fresh connection so he keeps context in long sessions. */
    var resumeContext: (() -> String?)? = null

    /** True from wake until you end the session. Dropped connections (the Live API resets
     * them every few minutes) reconnect on their own while this is set, and the recording
     * carries on. */
    private var wantAwake = false
    private var reconnecting = false

    /** Loudness of his chirp right now, 0…1. */
    val level: Double get() = chirps.level

    var volume: Double
        get() = volumePersistence.get()
        set(value) = volumePersistence.set(value)

    private var transport: RealtimeTransport? = null
    private var transcript = ""
    private var responseActive = false
    private var sleepAfterReply = false

    /** Holding the screen to ask. Released before the session was ready: ask as soon as it is. */
    private var holding = false
    private var askWhenReady = false
    private var chirpedThisResponse = false

    /** The locked session is live: nothing but the setup goes on the wire before this. */
    private var sessionReady = false
    private val pendingSends = mutableListOf<String>()
    private val pendingChunkRms = ConcurrentLinkedQueue<Double>()
    private val heldAudioQueue = ArrayDeque<String>()
    private var pcmMode = mic.supportsPcmEnergy
    private var heldChunkCount = 0
    private var heldSpeechDetected = false
    private var ambientRms = SpeechDetector.INITIAL_AMBIENT_RMS
    private var holdMaxRms = 0.0
    private var activityOpen = false
    var onLog: ((String) -> Unit)? = null

    /** Connects/mints that failed in a row without a setupComplete between them.
     * Three in a row means something's properly wrong — tell the user instead of
     * silently looping forever (port addition; the original retried endlessly). */
    private var consecutiveFailures = 0

    /** Failed wake mints in a row (reset once a token arrives) + next allowed wake mint timestamp. */
    private var consecutiveMintFailures = 0
    private var mintBackoffUntilMs = 0L

    /** Turns that were questions (said while holding, or asked when you let go). The Live
     * API has no item ids, so turns are numbered here and sealed at each exchange's end. */
    private val askedItems = mutableSetOf<String>()
    private var userTurnSerial = 0
    private var heardText = ""
    private var turnAnnounced = false
    private var awaitingQuestion = false
    private var toolsRunning = 0

    /** Counts wake attempts, so a stale wake watchdog can't fire into a later one. */
    private var wakeSerial = 0

    /** (v0.3.9) The reply watchdog's timer, armed by every caption delta and every
     * captionDone: he can never get stuck on the reply screen again (the M3.1
     * hardware report — a reply whose TurnComplete never arrived, or a chirp whose
     * completion callback never fired, used to leave him Speaking until the next
     * hold-to-ask). */
    private var replyJob: Job? = null

    /** (v0.3.9) A hard cap per state, armed on entry: nothing can leave him Thinking
     * or Speaking forever, whatever stopped — a hung tool callback, a reply that
     * trickles deltas forever. */
    private var stateCapJob: Job? = null
    private var stateSerial = 0

    /** (v0.3.9) True while a reply's exchange is still open (asked, said-hi or tool
     * results owed): a delta arriving after the reply watchdog called the quiet
     * over means the stream resumed — an honest slow leg — so he dips back into
     * Speaking instead of refilling the bubble from Listening. */
    private var streamOpen = false

    /** (v0.3.9) True from a deliberate stop until the server's turn really ends:
     * late deltas of a canceled reply must not refill the cleared bubble. */
    private var replyCanceled = false

    /** The silence watchdog (v0.3.7, quiescence since v0.3.8): armed where the server
     * owes the next word (an ask, a say-hi, tool results going back), refreshed by
     * every server word while the exchange is still open, stood down when it isn't.
     * `heardSinceAsk` is whether the server has spoken since the last ask — re-asking
     * inside the same silent stretch must NOT extend the deadline, or a zombie session
     * survives every retry (the 2026-10-25 log: five holds in 24 s, all into the void,
     * until a sleep-wake cycle re-minted). v0.3.8 closed the hole the user still felt:
     * a reply that died MID-STREAM used to stand the watchdog down for good on its
     * first word — now each word only moves the deadline, and a stream silent for the
     * full timeout is a dead session no matter how it started. */
    private var thinkSerial = 0
    private var thinkJob: Job? = null
    private var thinkArmed = false
    private var heardSinceAsk = true

    init {
        mic.onChunk = { samples, count ->
            recorder.append(samples, count)
            pendingChunkRms.add(SpeechDetector.chunkRms(samples, count))
        }
        mic.onAudioBase64 { base64 ->
            scope.launch { onMicAudio(base64) }
        }
    }

    private fun setState(new: State) {
        if (new == state) return
        state = new
        armStateCap(new)
        onStateChange?.invoke(new)
    }

    /** (v0.3.9) Never Thinking or Speaking longer than a hard cap, whatever the
     * cause. The cap is re-armed on every state change (each entry into Thinking or
     * Speaking restarts its own clock) and guarded by a serial, so a stale fire
     * can't cut down a later exchange. */
    private fun armStateCap(new: State) {
        stateCapJob?.cancel()
        val cap = when (new) {
            State.Thinking -> THINK_CAP_MS
            State.Speaking -> SPEAK_CAP_MS
            else -> return
        }
        val serial = ++stateSerial
        stateCapJob = scope.launch {
            delay(cap)
            if (stateSerial == serial && state == new) forceEndReply(clearBubble = true)
        }
    }

    /** (v0.3.9, fix a) Arms the reply watchdog: quiet for this long after the last
     * caption delta or captionDone and the reply is over — regardless of chirp
     * buffers or responseActive, exactly the two things that used to pin the reply
     * screen. */
    private fun armReplyWatchdog(ms: Long) {
        replyJob?.cancel()
        replyJob = scope.launch {
            delay(ms)
            if (state == State.Speaking || state == State.Thinking) endReply()
        }
    }

    /** (fix a) The reply is over for now — back to Listening whatever the chirp queue
     * or the response flag still claim. Reached only from the reply watchdog (the
     * fast path, finishIfQuiet, still runs first when everything is genuinely quiet).
     * Deliberately gentler than a cancel: the stream may still be alive (slow words),
     * so late deltas re-enter Speaking, and the 20 s silence recovery stays armed —
     * a stream that is truly dead still gets its session re-minted. */
    private fun endReply() {
        if (holding) return // your finger is already down; Asking shows
        if (toolsRunning > 0) return // the PC's tools legitimately own Thinking
        if (state == State.Speaking && transcript.isNotEmpty()) {
            // The stream died mid-reply: hand the PC its captionDone so the reading
            // timer tidies the bubble instead of leaving it up forever.
            onCaption?.invoke(transcript, true)
        }
        responseActive = false
        chirps.stopAll()
        replyJob?.cancel()
        if (state == State.Speaking || state == State.Thinking) {
            setState(State.Listening)
        }
    }

    /** (fixes b and d) Stops the exchange dead — the tap-to-cancel and the hard caps.
     * Late deltas of the stopped reply are ignored until its turn really ends. */
    private fun forceEndReply(clearBubble: Boolean) {
        replyCanceled = true
        streamOpen = false
        responseActive = false
        toolsRunning = 0
        chirps.stopAll()
        standDownSilenceWatchdog()
        awaitingQuestion = false
        replyJob?.cancel()
        if (clearBubble) onCaption?.invoke("", false) // hides the PC's bubble now
        if (!holding && (state == State.Speaking || state == State.Thinking)) {
            setState(State.Listening)
        }
    }

    /** (fix b) A single tap while he's thinking or speaking: stop the chirp, clear
     * the PC's bubble and go back to Listening. The server's own turn is left to
     * end by itself — its late deltas are ignored until it does. */
    fun cancel() {
        if (state != State.Speaking && state != State.Thinking) return
        if (!wantAwake) return
        forceEndReply(clearBubble = true)
    }

    // MARK: Wake and sleep

    fun toggle() = if (state == State.Asleep) wake() else sleep()

    fun wake() {
        if (state != State.Asleep) return
        wantAwake = true
        setState(State.Waking)
        val serial = ++wakeSerial
        requestMicPermission { granted ->
            if (!granted) {
                onCaption?.invoke("I need the microphone. Turn it on for Bluey in the phone's Settings.", true)
                wantAwake = false
                setState(State.Asleep)
                return@requestMicPermission
            }
            // The mic comes on the moment he wakes — before the session is even asked
            // for — exactly like the original ("once he's awake the mic is on the whole
            // time"). What's said now buffers and reaches the model when the session lands.
            try {
                startAudio()
            } catch (e: Exception) {
                onCaption?.invoke("I couldn't start the microphone: ${e.message}", true)
                wantAwake = false
                setState(State.Asleep)
                return@requestMicPermission
            }
            val waitMs = (mintBackoffUntilMs - nowMs()).coerceAtLeast(0L)
            if (waitMs > 0L) {
                onLog?.invoke("backing off wake mint for ${waitMs}ms (failures=$consecutiveMintFailures)")
                scope.launch {
                    delay(waitMs)
                    if (!wantAwake || state != State.Waking || wakeSerial != serial) return@launch
                    dispatchWakeMint()
                }
            } else {
                dispatchWakeMint()
            }
        }
    }

    private fun dispatchWakeMint() {
        // Never a silent smile: if the token never comes back — a mint that hung on
        // the PC, a PC that went away mid-request — say so and stop.
        armWakeWatchdog()
        val request = requestToken
        if (request == null) {
            wantAwake = false
            setState(State.Asleep)
            return
        }
        request { token, model, error ->
            if (state != State.Waking) return@request
            if (token == null) {
                consecutiveMintFailures++
                val backoff = mintBackoffMs(consecutiveMintFailures)
                mintBackoffUntilMs = nowMs() + backoff
                onLog?.invoke("wake mint failed ($consecutiveMintFailures in a row, next backoff ${backoff}ms)")
                wantAwake = false
                setState(State.Asleep)
                val message = sessionErrorMessage(error)
                onCaption?.invoke(message, true)
                onSessionError?.invoke(message)
            } else {
                consecutiveMintFailures = 0
                mintBackoffUntilMs = 0L
                connect(token, model)
            }
        }
    }

    fun sleep() {
        val wasRunning = wantAwake || transport != null
        wantAwake = false
        wakeSerial++
        reconnecting = false
        standDownSilenceWatchdog()
        replyJob?.cancel()
        stateCapJob?.cancel()
        replyCanceled = false
        streamOpen = false
        recorder.finish()
        if (wasRunning) onSessionEnd?.invoke()
        askedItems.clear()
        awaitingQuestion = false
        transport?.close()
        transport = null
        sessionReady = false
        pendingSends.clear()
        pendingChunkRms.clear()
        heldAudioQueue.clear()
        pcmMode = mic.supportsPcmEnergy
        heldChunkCount = 0
        heldSpeechDetected = false
        ambientRms = SpeechDetector.INITIAL_AMBIENT_RMS
        holdMaxRms = 0.0
        activityOpen = false
        stopAudio()
        transcript = ""
        responseActive = false
        sleepAfterReply = false
        holding = false
        askWhenReady = false
        toolsRunning = 0
        heardText = ""
        turnAnnounced = false
        chirps.stopAll()
        setState(State.Asleep)
    }

    /** Says a quick hi (for checking the chirp volume). */
    fun sayHi() {
        if (transport == null) {
            wake()
            return
        }
        responseActive = true
        streamOpen = true
        transcript = ""
        chirpedThisResponse = false
        send(RealtimeEvents.sayHi("Reply with a quick, cheerful hi in under eight words."))
        armSilenceWatchdog()
    }

    // MARK: Hold to ask

    /** You pressed and held the screen: what you say now is the question. */
    fun beginAsk() {
        holding = true
        askWhenReady = false
        heldChunkCount = 0
        heldSpeechDetected = false
        holdMaxRms = 0.0
        heldAudioQueue.clear()
        replyCanceled = false // a new question is coming; deltas are welcome again
        onCaption?.invoke("", false) // clears his last bubble
        if (state == State.Asleep) {
            wake()
            return
        }
        // Only open activity eagerly if we haven't switched into real PCM noise gating
        // (keeps FakeMic unit tests synchronous) — otherwise open the instant speech begins.
        if (sessionReady && !pcmMode) openHeldActivityWithPreroll()
        // Thinking included (v0.3.7): holding while he's (possibly hung) thinking
        // shows the all-ears face instead of a button that seems dead.
        if (state == State.Listening || state == State.Speaking || state == State.Thinking) setState(State.Asking)
    }

    /** You let go: he answers (or does the thing) using everything he's heard as context. */
    fun endAsk() {
        if (!holding) return
        holding = false
        if (isSilentHold()) {
            skipSilentHold()
            return
        }
        if (!sessionReady) {
            askWhenReady = true
            if (transport != null && state != State.Waking) enterThinkingForPendingAsk()
            return
        }
        ask()
    }

    private fun isSilentHold(): Boolean = heldChunkCount > 0 && !heldSpeechDetected

    private fun skipSilentHold() {
        onLog?.invoke("silent hold skipped (chunks=$heldChunkCount maxRms=${holdMaxRms.toInt()} ambient=${ambientRms.toInt()} thresh=${SpeechDetector.threshold(ambientRms).toInt()})")
        askWhenReady = false
        heldAudioQueue.clear()
        heldChunkCount = 0
        if (activityOpen && sessionReady) {
            transport?.send(RealtimeEvents.activityEnd)
            activityOpen = false
        }
        if (state == State.Asking) setState(State.Listening)
    }

    private fun enterThinkingForPendingAsk() {
        beginThinkingState()
        armSilenceWatchdog()
    }

    private fun beginThinkingState() {
        replyCanceled = false
        streamOpen = true // a reply is owed from here to its TurnComplete
        setState(State.Thinking)
        awaitingQuestion = true
        // A response is now expected — the Live API has no response.created to mark it.
        responseActive = true
        transcript = ""
        chirpedThisResponse = false
    }

    private fun ask() {
        askWhenReady = false
        beginThinkingState()
        // Always ensure activityStart preceded any spoken audio and activityEnd closes it.
        if (!activityOpen) openHeldActivityWithPreroll()
        send(RealtimeEvents.activityEnd)
        activityOpen = false
        heldAudioQueue.clear()
        onLog?.invoke("ask sent (activityEnd)")
        armSilenceWatchdog()
    }

    private fun openHeldActivityWithPreroll() {
        if (!sessionReady || activityOpen) return
        onLog?.invoke("activityStart (preroll=${heldAudioQueue.size})")
        transport?.send(RealtimeEvents.activityStart)
        activityOpen = true
        while (heldAudioQueue.isNotEmpty()) {
            transport?.send(RealtimeEvents.audioChunk(heldAudioQueue.removeFirst()))
        }
    }

    private fun queueHeldAudio(base64: String, maxChunks: Int = MAX_PREREADY_CHUNKS) {
        if (heldAudioQueue.size >= maxChunks) heldAudioQueue.removeFirst()
        heldAudioQueue.addLast(base64)
    }

    private fun onMicAudio(base64: String) {
        val rms = pendingChunkRms.poll()
        if (rms != null) pcmMode = true
        val isSpeech = if (rms != null) {
            if (!holding && !askWhenReady) {
                ambientRms = SpeechDetector.updateAmbient(ambientRms, rms)
            }
            SpeechDetector.isSpeechRms(rms, ambientRms)
        } else {
            true
        }
        if (!wantAwake) return

        if (holding || askWhenReady) {
            if (rms != null) {
                heldChunkCount++
                if (rms > holdMaxRms) holdMaxRms = rms
            }
            if (isSpeech) {
                if (!heldSpeechDetected && rms != null) {
                    onLog?.invoke("speech detected (rms=${rms.toInt()} ambient=${ambientRms.toInt()} thresh=${SpeechDetector.threshold(ambientRms).toInt()})")
                }
                heldSpeechDetected = true
            }

            if (!sessionReady) {
                if (holding) queueHeldAudio(base64)
                return
            }

            if (heldSpeechDetected || !pcmMode) {
                if (!activityOpen) openHeldActivityWithPreroll()
                transport?.send(RealtimeEvents.audioChunk(base64))
            } else {
                queueHeldAudio(base64, maxChunks = MAX_PREROLL_CHUNKS)
            }
            return
        }

        if (!sessionReady) return
        transport?.send(RealtimeEvents.audioChunk(base64))
    }

    // MARK: Connection

    private fun connect(token: String, model: String?) {
        val fresh = makeTransport()
        transport = fresh
        sessionReady = false
        activityOpen = false
        pendingSends.clear()
        onLog?.invoke("connecting ws (reconnecting=$reconnecting, holding=$holding, askWhenReady=$askWhenReady)")
        fresh.connect(
            token,
            onEvent = { text -> scope.launch { handle(text) } },
            onClosed = { scope.launch { if (transport === fresh) onTransportClosed() } },
        )
        // The setup names the model; everything else about the session is locked in the
        // token the PC minted. OkHttp queues it until the socket opens, so it stays first.
        fresh.send(RealtimeEvents.setup(model))
        if (!reconnecting) {
            // Exactly like the original's connect(): with the token in hand he's up —
            // mic on (it's been running since wake), session started, a chirp, and
            // listening — without waiting for the server to acknowledge the setup.
            // Pre-setup held turns buffer safely until setupComplete, when activityStart +
            // held audio + activityEnd flush in exact protocol order.
            onSessionStart?.invoke()
            chirp(syllables = 2)
            when {
                askWhenReady -> {
                    if (isSilentHold()) {
                        skipSilentHold()
                        setState(State.Listening)
                    } else {
                        enterThinkingForPendingAsk()
                    }
                }
                holding -> setState(State.Asking)
                else -> setState(State.Listening)
            }
        }
    }

    /** The locked session is live: flush anything that queued while connecting. First
     * connections already came up at connect() time (like the original — mic, chirp,
     * listening); reconnects remind him what was said. */
    private fun onSessionReady() {
        onLog?.invoke("setupComplete (reconnecting=$reconnecting, holding=$holding, askWhenReady=$askWhenReady, buffered=${heldAudioQueue.size})")
        sessionReady = true
        consecutiveFailures = 0
        flushPending()
        if (reconnecting) {
            // Same session, new connection: the mic and recording never stopped. Remind him what was said.
            reconnecting = false
            val context = resumeContext?.invoke()
            if (!context.isNullOrEmpty()) send(RealtimeEvents.contextReplay(context))
        }
        when {
            askWhenReady -> {
                if (isSilentHold()) {
                    skipSilentHold()
                    setState(State.Listening)
                } else {
                    heardSinceAsk = true // start the 20 s answer timer from when the queued ask hits the wire
                    ask()
                }
            }
            holding -> {
                if (!pcmMode || heldSpeechDetected) openHeldActivityWithPreroll()
                if (state != State.Asking) setState(State.Asking)
            }
            state == State.Waking -> setState(State.Listening)
        }
    }

    /** The connection dropped mid-session: get a new token and carry on, keeping the mic and recording running. */
    private fun reconnect(attempt: Int = 0) {
        transport = null
        sessionReady = false
        responseActive = false
        toolsRunning = 0
        if (!wantAwake) return
        val request = requestToken ?: return
        reconnecting = true
        request { token, model, _ ->
            scope.launch {
                if (!wantAwake || transport != null) return@launch
                if (token != null) {
                    consecutiveMintFailures = 0
                    mintBackoffUntilMs = 0L
                    connect(token, model)
                } else {
                    // The PC may be briefly away; keep trying, exactly like the original
                    // (the recording continues meanwhile). A dead WSS — not a dead PC —
                    // is what onTransportClosed caps.
                    val backoff = (2_000L + attempt * 3_000L).coerceAtMost(30_000L)
                    delay(backoff)
                    if (wantAwake) reconnect(attempt + 1)
                }
            }
        }
    }

    private fun onTransportClosed() {
        onLog?.invoke("transport closed (wantAwake=$wantAwake, failures=${consecutiveFailures + 1})")
        transport = null
        sessionReady = false
        activityOpen = false
        responseActive = false
        toolsRunning = 0
        standDownSilenceWatchdog()
        if (!wantAwake) {
            sleep()
            return
        }
        // Three connections in a row that never reached setupComplete means something
        // is properly wrong (no internet, blocked region, dead token) — say so and
        // stop, instead of minting and failing silently forever (port addition).
        if (++consecutiveFailures >= MAX_CONSECUTIVE_FAILURES) {
            giveUp("I can't get into the Gemini session — check the phone's internet" +
                " (and the API key on the PC), then hold the screen to try again.")
            return
        }
        reconnect()
    }

    /** Stops trying and says why — the anti-silence guarantee for a dead session. */
    private fun giveUp(message: String) {
        onCaption?.invoke(message, true)
        onSessionError?.invoke(message)
        sleep()
    }

    /** Never a silent smile: if the session never lands — a mint that hung on the PC,
     *  a PC that went away mid-recovery — say so and stop. Shared by wake and the
     *  silence watchdog's own recovery (v0.3.7). */
    private fun armWakeWatchdog() {
        val serial = ++wakeSerial
        scope.launch {
            delay(WAKE_TIMEOUT_MS)
            if (wakeSerial == serial && !sessionReady && wantAwake) {
                giveUp("I can't reach Gemini — it's taking too long. Check that the PC is on and online, then hold the screen to try again.")
            }
        }
    }

    // MARK: The silence watchdog

    /** Arms the zombie-session watchdog unless one already covers this silent
     * stretch — a re-ask must not reset the clock (the 2026-10-25 log: five holds
     * in 24 s, all into the void). Called wherever the server owes the next word:
     * an ask, a say-hi, tool results going back. */
    private fun armSilenceWatchdog() {
        if (thinkArmed && !heardSinceAsk) return
        heardSinceAsk = false
        restartSilenceWatchdog()
    }

    /** Proof of life arrived mid-exchange: the deadline moves forward (v0.3.8 —
     * a reply that dies mid-stream is a zombie too, not an eternal "slow answer"). */
    private fun refreshSilenceWatchdog() {
        heardSinceAsk = true
        restartSilenceWatchdog()
    }

    private fun restartSilenceWatchdog() {
        thinkArmed = true
        val serial = ++thinkSerial
        thinkJob?.cancel()
        thinkJob = scope.launch {
            delay(THINK_TIMEOUT_MS)
            if (thinkSerial == serial && wantAwake) recoverDeadSession()
        }
    }

    private fun standDownSilenceWatchdog() {
        heardSinceAsk = true
        thinkArmed = false
        thinkJob?.cancel()
    }

    /** The session stopped answering — the socket may still be open, but nothing is
     * behind it (the Live API resets its sessions every few minutes; a silent reset
     * leaves sends "succeeding" into the void). Tear it down and mint a fresh one —
     * the cure every time, per the logs — instead of leaving him stuck thinking. */
    private fun recoverDeadSession() {
        onLog?.invoke("silence watchdog recovering dead session")
        thinkArmed = false
        heardSinceAsk = true
        consecutiveFailures = 0
        transport?.close()
        transport = null
        sessionReady = false
        activityOpen = false
        responseActive = false
        toolsRunning = 0
        pendingSends.clear()
        heldAudioQueue.clear()
        askWhenReady = false
        transcript = ""
        setState(State.Waking) // honest: a fresh session is being minted right now
        onCaption?.invoke(LOST_SESSION_MESSAGE, true)
        if (wantAwake) {
            armWakeWatchdog()
            reconnect()
        }
    }

    /** The user-facing text for a token that never came. */
    private fun sessionErrorMessage(error: String?): String = when (error) {
        NO_PC -> "I can't find your PC. Check Bluey is running on the computer and both are on the same Wi-Fi — or type the PC's address on the pairing screen (a USB cable works too)."
        null -> "The Gemini session couldn't start — try again in a moment."
        else -> error
    }

    private fun send(json: String) {
        if (!sessionReady) {
            pendingSends.add(json) // nothing but the setup goes before setupComplete
            return
        }
        transport?.send(json)
    }

    private fun flushPending() {
        if (pendingSends.isEmpty()) return
        val queued = pendingSends.toList()
        pendingSends.clear()
        queued.forEach { transport?.send(it) }
    }

    // MARK: Events

    private fun handle(text: String) {
        when (val event = RealtimeEvents.parse(text)) {
            RealtimeEvents.Event.SetupComplete -> onSessionReady()

            is RealtimeEvents.Event.TextDelta -> {
                if ((responseActive || awaitingQuestion) && toolsRunning == 0) refreshSilenceWatchdog()
                else standDownSilenceWatchdog()
                // A delta landing while you hold is the tail of the reply you just cut
                // off — the bubble was cleared for your question, and stale words
                // must not re-fill it (the mid-answer fragment that flashed on
                // 2026-10-25). Same for the tail of a reply stopped by a tap (v0.3.9).
                if (holding || replyCanceled) return
                // Output transcriptions may arrive as deltas or as running text.
                transcript = if (event.delta.length >= transcript.length &&
                    event.delta.startsWith(transcript)
                ) event.delta else transcript + event.delta
                if (!chirpedThisResponse && transcript.isNotBlank()) {
                    chirpedThisResponse = true
                    // A reply is streaming in — whether it follows an ask, a say-hi or a
                    // tool result — so he's busy until its turn completes.
                    responseActive = true
                    setState(State.Speaking)
                    chirp(syllables = transcript.split(" ").size.coerceIn(3, 5))
                } else if (streamOpen && state == State.Listening) {
                    // The stream resumed after the reply watchdog called the quiet
                    // over (v0.3.9): an honest slow leg, not a dead one — he's
                    // mid-reply again, not a listening face with a refilling bubble.
                    setState(State.Speaking)
                }
                onCaption?.invoke(transcript, false)
                armReplyWatchdog(REPLY_DELTA_TIMEOUT_MS) // quiet 5 s = the reply is over
            }

            is RealtimeEvents.Event.UserTranscript -> {
                if (holding || askWhenReady) {
                    heldSpeechDetected = true
                    if (holding && sessionReady && !activityOpen) openHeldActivityWithPreroll()
                }
                if (!turnAnnounced) {
                    turnAnnounced = true
                    onUserTurn?.invoke(currentTurnId(), holding || awaitingQuestion)
                }
                heardText = if (event.text.length >= heardText.length && event.text.startsWith(heardText)) {
                    event.text
                } else {
                    heardText + event.text
                }
                val asked = holding || awaitingQuestion
                if (asked) askedItems.add(currentTurnId())
                onUserWords?.invoke(currentTurnId(), heardText, asked)
            }

            RealtimeEvents.Event.TurnComplete -> {
                responseActive = false
                // The exchange is over and healthy — the clock's job is done (without
                // this, the completing event itself would re-arm it into idle
                // listening and every finished chat would "recover" 20 s later).
                standDownSilenceWatchdog()
                val wasCanceled = replyCanceled
                replyCanceled = false // the turn really ended; deltas are welcome again
                streamOpen = false
                if (transcript.isNotEmpty() && !wasCanceled) {
                    onCaption?.invoke(transcript, true)
                    onReply?.invoke(transcript)
                }
                awaitingQuestion = false
                sealUserTurn()
                finishIfQuiet()
                // The backstop: even if the chirp queue or anything else still pins
                // the reply screen, this fires him back to Listening 1.5 s later.
                armReplyWatchdog(REPLY_DONE_TIMEOUT_MS)
            }

            RealtimeEvents.Event.Interrupted -> {
                // You started a new ask mid-reply; the bubble was already cleared.
                responseActive = false
                replyCanceled = false
                streamOpen = false
                standDownSilenceWatchdog() // that exchange is over; your ask re-arms
                finishIfQuiet()
                armReplyWatchdog(REPLY_DONE_TIMEOUT_MS)
            }

            is RealtimeEvents.Event.ToolCalls -> {
                responseActive = false
                streamOpen = true // words are owed once the results go back
                if (state != State.Speaking) setState(State.Thinking)
                // The PC's turn now: no server words arrive while its tools run, so
                // the silence clock pauses here and re-arms when the results go
                // back (runTools) — otherwise an honest tool leg would time out.
                standDownSilenceWatchdog()
                runTools(event.calls)
            }

            RealtimeEvents.Event.Ignored -> {}
        }
    }

    private fun currentTurnId() = "u$userTurnSerial"

    /** One exchange is over: what you said next starts a fresh turn in the transcript. */
    private fun sealUserTurn() {
        turnAnnounced = false
        userTurnSerial++
        heardText = ""
    }

    private fun runTools(calls: List<RealtimeEvents.FunctionCall>) {
        var remaining = calls.size
        toolsRunning += 1
        val results = mutableListOf<RealtimeEvents.ToolResult>()
        val images = mutableListOf<String>()
        for (call in calls) {
            if (call.name == "go_to_sleep") sleepAfterReply = true
            // The PC's link answers asynchronously; this hop back onto the machine's
            // single thread mirrors the original's DispatchQueue.main hop from the
            // tool callback.
            val finish: (String, String?) -> Unit = { output, image ->
                scope.launch {
                    if (transport == null) return@launch
                    if (call.name == "web_research") {
                        val marker = "\n---REPORT---\n"
                        val at = output.indexOf(marker)
                        if (at >= 0) onReport?.invoke(output.substring(at + marker.length))
                    }
                    results.add(RealtimeEvents.ToolResult(call.callId, call.name, output))
                    image?.let { images.add(it) }
                    remaining -= 1
                    if (remaining == 0) {
                        toolsRunning = maxOf(0, toolsRunning - 1)
                        // The outputs go back first; blocking tools resume the model on
                        // them. Screenshots follow as a user turn that completes it, so
                        // he can actually see the screen for the reply — the original's
                        // input_image + response.create order.
                        send(RealtimeEvents.toolResponse(results))
                        for (image in images) send(RealtimeEvents.imageTurn(image))
                        // The model owes words again — the silence clock re-arms (v0.3.8),
                        // unless this is the tail of a reply the user already stopped.
                        if (!replyCanceled) armSilenceWatchdog()
                    }
                }
            }
            val runner = runTool
            if (runner != null) runner(call.name, call.arguments, finish) else finish("The PC isn't connected.", null)
        }
    }

    /** Back to listening once he's replied and chirped (or asleep, if he said goodbye). */
    private fun finishIfQuiet() {
        if (chirps.pendingBuffers > 0 || responseActive || toolsRunning > 0) return
        if (sleepAfterReply) {
            sleep()
            return
        }
        if (state == State.Speaking || state == State.Thinking) {
            setState(if (holding) State.Asking else State.Listening)
        }
    }

    // MARK: Audio

    private fun startAudio() {
        if (!mic.active) mic.start()
    }

    private fun stopAudio() {
        mic.stop()
    }

    companion object {
        /** Sentinel error for "the PC link wasn't there at all". */
        const val NO_PC = "no-pc"

        /** Failed connects/mints in a row before giving up and saying so. */
        const val MAX_CONSECUTIVE_FAILURES = 3

        /** How long a wake may sit in Waking before giving up with a message — a mint
         * that hung on the PC or a request that never came back (port addition; the
         * original's fast local mints never exposed this). 30 s since v0.3.5: the
         * ask's own patience budget (8 s landing + 6 s ask + heal + retry) must fit
         * inside it, or the watchdog would cut a still-healing ask down. */
        const val WAKE_TIMEOUT_MS = 30_000L

        /** How long an ask may go unanswered before the session is declared dead and
         * re-minted (v0.3.7). Also how long a STREAM may fall silent mid-reply before
         * the same verdict (v0.3.8) — honest deltas arrive over a second or two, so
         * a full window of stream-silence is death. Generous next to the slowest
         * honest leg on record (a web_research round trip answered in ~11 s), far
         * below the dead zone it cures. Re-asks inside the same silence don't
         * extend it. */
        const val THINK_TIMEOUT_MS = 20_000L

        /** What he says when the silence watchdog had to re-mint the session. */
        const val LOST_SESSION_MESSAGE =
            "I lost the line to Gemini for a moment — hold the screen and ask me again."

        /** (v0.3.9, fix a) Quiet after the last caption delta before the reply is
         * declared over — honest transcription deltas arrive over a second or two as
         * he talks, so five full seconds of stream silence is a finished (or dead)
         * reply no matter what the chirp queue or the response flag still claim. A
         * stream that resumes after this simply dips him back into Speaking. */
        const val REPLY_DELTA_TIMEOUT_MS = 5_000L

        /** (v0.3.9, fix a) Quiet after a captionDone before he must be back to
         * Listening. The normal path (finishIfQuiet) is instant when all is quiet;
         * this is the backstop for the cases it used to miss. */
        const val REPLY_DONE_TIMEOUT_MS = 1_500L

        /** (v0.3.9, fix d) Hard caps: never sit in Thinking or Speaking longer than
         * this, whatever the cause. Thinking's 60 s sits above the 20 s silence
         * watchdog AND the slowest honest tool leg on record (~11 s, budgeting up to
         * a 30 s leg plus the 20 s post-tool window = 50 s); Speaking's 120 s only
         * ever trips on a pathological never-ending stream (every honest reply ends
         * far sooner via its deltas). */
        const val THINK_CAP_MS = 60_000L
        const val SPEAK_CAP_MS = 120_000L
        const val MAX_PREREADY_CHUNKS = 100
        const val MAX_PREROLL_CHUNKS = 4

        /** Cooldown after repeated wake mint failures (first retry stays immediate, then
         *  2s, 5s, 8s… capped at 30s) so an unreachable key/DNS never hammers every second. */
        fun mintBackoffMs(failures: Int): Long =
            if (failures <= 1) 0L else (2_000L + (failures - 2) * 3_000L).coerceAtMost(30_000L)
    }

    private fun chirp(syllables: Int) {
        chirps.play(ChirpSynth.synthesize(syllables), volume.toFloat()) {
            scope.launch { finishIfQuiet() }
        }
    }
}

/**
 * Adaptive RMS energy detector on 16 kHz PCM16 mic chunks so an accidental/empty hold
 * (room noise/AGC only) doesn't trigger a hallucinated response in another language.
 */
object SpeechDetector {
    const val MIN_RMS = 380.0
    const val INITIAL_AMBIENT_RMS = 150.0
    const val MAX_AMBIENT_RMS = 600.0
    const val AMBIENT_MULTIPLIER = 2.4

    fun chunkRms(samples: ShortArray, count: Int): Double {
        if (count <= 0) return 0.0
        var sumSq = 0.0
        for (i in 0 until count) {
            val s = samples[i].toDouble()
            sumSq += s * s
        }
        return sqrt(sumSq / count)
    }

    fun updateAmbient(current: Double, sampleRms: Double): Double =
        if (sampleRms < current) current * 0.85 + sampleRms * 0.15
        else (current * 0.96 + sampleRms * 0.04).coerceAtMost(MAX_AMBIENT_RMS)

    fun threshold(ambientRms: Double = INITIAL_AMBIENT_RMS): Double =
        maxOf(MIN_RMS, ambientRms * AMBIENT_MULTIPLIER)

    fun isSpeechRms(rms: Double, ambientRms: Double = INITIAL_AMBIENT_RMS): Boolean =
        rms >= threshold(ambientRms)

    fun hasSpeech(samples: ShortArray, count: Int, ambientRms: Double = INITIAL_AMBIENT_RMS): Boolean =
        isSpeechRms(chunkRms(samples, count), ambientRms)
}
