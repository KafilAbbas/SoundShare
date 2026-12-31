package com.soundshare.listener.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Headphones
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.Visibility
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material.icons.filled.VolumeOff
import androidx.compose.material.icons.filled.VolumeUp
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FilterChipDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.tooling.preview.Devices
import androidx.compose.ui.tooling.preview.Preview
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.soundshare.listener.domain.AudioPreset
import com.soundshare.listener.domain.ConnectionPhase
import com.soundshare.listener.domain.RelayConnectionSnapshot
import com.soundshare.listener.ui.theme.SoundShareAccent
import com.soundshare.listener.ui.theme.SoundShareAccent2
import com.soundshare.listener.ui.theme.SoundShareDanger
import com.soundshare.listener.ui.theme.SoundShareDim
import com.soundshare.listener.ui.theme.SoundShareFaint
import com.soundshare.listener.ui.theme.SoundShareInk
import com.soundshare.listener.ui.theme.SoundShareShell
import com.soundshare.listener.ui.theme.SoundShareStroke
import com.soundshare.listener.ui.theme.SoundShareSurface
import com.soundshare.listener.ui.theme.SoundShareSurfaceVariant
import com.soundshare.listener.ui.theme.SoundShareText
import com.soundshare.listener.ui.theme.SoundShareTheme
import com.soundshare.listener.ui.theme.SoundShareWarn
import java.util.Locale
import kotlin.math.abs
import kotlin.math.roundToInt

@Composable
fun ListenerScreen(
    state: ListenerUiState,
    onHostChanged: (String) -> Unit,
    onPortChanged: (String) -> Unit,
    onPasswordChanged: (String) -> Unit,
    onTogglePasswordVisibility: () -> Unit,
    onToggleConnect: () -> Unit,
    onPresetSelected: (AudioPreset) -> Unit,
    onVolumeChanged: (Int) -> Unit,
    onBassChanged: (Float) -> Unit,
    onDialogueChanged: (Float) -> Unit,
    onTrebleChanged: (Float) -> Unit,
    onStereoWidthChanged: (Int) -> Unit,
    onJitterBufferChanged: (Int) -> Unit,
    onNightModeChanged: (Boolean) -> Unit,
    onToggleMute: () -> Unit,
    onResetTuning: () -> Unit,
    modifier: Modifier = Modifier
) {
    val backgroundBrush = Brush.radialGradient(
        colors = listOf(Color(0xFF11343A), SoundShareShell)
    )

    Box(
        modifier = modifier
            .fillMaxSize()
            .background(backgroundBrush)
            .safeDrawingPadding()
    ) {
        BoxWithConstraints(modifier = Modifier.fillMaxSize()) {
            val isExpanded = maxWidth >= 700.dp

            if (isExpanded) {
                // Tablet / Foldable / Landscape two-pane console
                Row(
                    modifier = Modifier
                        .fillMaxSize()
                        .padding(horizontal = 24.dp, vertical = 20.dp),
                    horizontalArrangement = Arrangement.spacedBy(20.dp)
                ) {
                    Column(
                        modifier = Modifier
                            .weight(0.46f)
                            .verticalScroll(rememberScrollState()),
                        verticalArrangement = Arrangement.spacedBy(16.dp)
                    ) {
                        HeaderBlock(state = state)
                        ConnectionCard(
                            state = state,
                            onHostChanged = onHostChanged,
                            onPortChanged = onPortChanged,
                            onPasswordChanged = onPasswordChanged,
                            onTogglePasswordVisibility = onTogglePasswordVisibility,
                            onToggleConnect = onToggleConnect
                        )
                        TelemetryCard(state = state)
                    }

                    Column(
                        modifier = Modifier
                            .weight(0.54f)
                            .verticalScroll(rememberScrollState()),
                        verticalArrangement = Arrangement.spacedBy(16.dp)
                    ) {
                        TuningCard(
                            state = state,
                            onPresetSelected = onPresetSelected,
                            onVolumeChanged = onVolumeChanged,
                            onBassChanged = onBassChanged,
                            onDialogueChanged = onDialogueChanged,
                            onTrebleChanged = onTrebleChanged,
                            onStereoWidthChanged = onStereoWidthChanged,
                            onJitterBufferChanged = onJitterBufferChanged,
                            onNightModeChanged = onNightModeChanged,
                            onToggleMute = onToggleMute,
                            onResetTuning = onResetTuning
                        )
                    }
                }
            } else {
                // Phone portrait single-column layout
                Box(
                    modifier = Modifier.fillMaxSize(),
                    contentAlignment = Alignment.TopCenter
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .widthIn(max = 520.dp)
                            .verticalScroll(rememberScrollState())
                            .padding(horizontal = 16.dp, vertical = 16.dp),
                        verticalArrangement = Arrangement.spacedBy(14.dp)
                    ) {
                        HeaderBlock(state = state)
                        ConnectionCard(
                            state = state,
                            onHostChanged = onHostChanged,
                            onPortChanged = onPortChanged,
                            onPasswordChanged = onPasswordChanged,
                            onTogglePasswordVisibility = onTogglePasswordVisibility,
                            onToggleConnect = onToggleConnect
                        )
                        TelemetryCard(state = state)
                        TuningCard(
                            state = state,
                            onPresetSelected = onPresetSelected,
                            onVolumeChanged = onVolumeChanged,
                            onBassChanged = onBassChanged,
                            onDialogueChanged = onDialogueChanged,
                            onTrebleChanged = onTrebleChanged,
                            onStereoWidthChanged = onStereoWidthChanged,
                            onJitterBufferChanged = onJitterBufferChanged,
                            onNightModeChanged = onNightModeChanged,
                            onToggleMute = onToggleMute,
                            onResetTuning = onResetTuning
                        )
                        Spacer(modifier = Modifier.height(12.dp))
                    }
                }
            }
        }
    }
}

@Composable
private fun HeaderBlock(state: ListenerUiState) {
    val badgeColor = when (state.connection.phase) {
        ConnectionPhase.LIVE -> SoundShareAccent
        ConnectionPhase.AUTHENTICATING,
        ConnectionPhase.CONNECTING,
        ConnectionPhase.RECONNECTING -> SoundShareWarn
        ConnectionPhase.AUTH_FAILED,
        ConnectionPhase.RATE_LIMITED,
        ConnectionPhase.ERROR -> SoundShareDanger
        ConnectionPhase.DISCONNECTED -> SoundShareDim
    }

    val badgeLabel = when (state.connection.phase) {
        ConnectionPhase.LIVE -> "CONNECTED · LIVE"
        ConnectionPhase.AUTHENTICATING -> "VERIFYING PASSWORD"
        ConnectionPhase.CONNECTING -> "CONNECTING"
        ConnectionPhase.RECONNECTING -> "RECONNECTING"
        ConnectionPhase.AUTH_FAILED -> "ACCESS DENIED"
        ConnectionPhase.RATE_LIMITED -> "LOCKED OUT (30S)"
        ConnectionPhase.ERROR -> "ERROR"
        ConnectionPhase.DISCONNECTED -> "LOCKED · PASSWORD REQUIRED"
    }

    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Surface(
            color = badgeColor.copy(alpha = 0.14f),
            shape = RoundedCornerShape(99.dp)
        ) {
            Row(
                modifier = Modifier.padding(horizontal = 12.dp, vertical = 5.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                Icon(
                    imageVector = if (state.connection.phase == ConnectionPhase.LIVE) {
                        Icons.Filled.Headphones
                    } else {
                        Icons.Filled.Lock
                    },
                    contentDescription = null,
                    tint = badgeColor,
                    modifier = Modifier.size(14.dp)
                )
                Text(
                    text = badgeLabel,
                    fontSize = 10.5.sp,
                    fontWeight = FontWeight.Bold,
                    letterSpacing = 0.6.sp,
                    color = badgeColor
                )
            }
        }

        Text(
            text = "SoundShare Listener",
            style = MaterialTheme.typography.headlineSmall
        )
        Text(
            text = "Connect to your PC's Wi-Fi Relay Server with the host password, stream live audio, and tune EQ just for this device.",
            style = MaterialTheme.typography.bodyMedium
        )
    }
}

@Composable
private fun ConnectionCard(
    state: ListenerUiState,
    onHostChanged: (String) -> Unit,
    onPortChanged: (String) -> Unit,
    onPasswordChanged: (String) -> Unit,
    onTogglePasswordVisibility: () -> Unit,
    onToggleConnect: () -> Unit
) {
    val fieldColors = OutlinedTextFieldDefaults.colors(
        focusedBorderColor = SoundShareAccent,
        unfocusedBorderColor = SoundShareStroke,
        focusedTextColor = SoundShareText,
        unfocusedTextColor = SoundShareText,
        cursorColor = SoundShareAccent,
        focusedContainerColor = Color(0x10FFFFFF),
        unfocusedContainerColor = Color(0x0DFFFFFF),
        focusedLabelColor = SoundShareAccent,
        unfocusedLabelColor = SoundShareDim
    )

    Card(
        colors = CardDefaults.cardColors(containerColor = SoundShareSurface.copy(alpha = 0.94f)),
        border = BorderStroke(1.dp, SoundShareStroke),
        shape = RoundedCornerShape(20.dp),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier.padding(18.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Text(
                text = "SERVER CONNECTION",
                style = MaterialTheme.typography.labelSmall
            )

            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                OutlinedTextField(
                    value = state.hostInput,
                    onValueChange = onHostChanged,
                    label = { Text("Host IP or URL") },
                    placeholder = { Text("192.168.1.42", color = SoundShareFaint) },
                    enabled = state.canEditConnection,
                    singleLine = true,
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Uri,
                        imeAction = ImeAction.Next
                    ),
                    colors = fieldColors,
                    shape = RoundedCornerShape(12.dp),
                    modifier = Modifier.weight(1f)
                )

                OutlinedTextField(
                    value = state.portInput,
                    onValueChange = onPortChanged,
                    label = { Text("Port") },
                    enabled = state.canEditConnection,
                    singleLine = true,
                    keyboardOptions = KeyboardOptions(
                        keyboardType = KeyboardType.Number,
                        imeAction = ImeAction.Next
                    ),
                    colors = fieldColors,
                    shape = RoundedCornerShape(12.dp),
                    modifier = Modifier.width(96.dp)
                )
            }

            OutlinedTextField(
                value = state.passwordInput,
                onValueChange = onPasswordChanged,
                label = { Text("Server password") },
                placeholder = { Text("Enter host password", color = SoundShareFaint) },
                enabled = state.canEditConnection,
                singleLine = true,
                visualTransformation = if (state.passwordVisible) {
                    VisualTransformation.None
                } else {
                    PasswordVisualTransformation()
                },
                trailingIcon = {
                    IconButton(onClick = onTogglePasswordVisibility) {
                        Icon(
                            imageVector = if (state.passwordVisible) {
                                Icons.Filled.VisibilityOff
                            } else {
                                Icons.Filled.Visibility
                            },
                            contentDescription = if (state.passwordVisible) {
                                "Hide server password"
                            } else {
                                "Show server password"
                            },
                            tint = SoundShareDim
                        )
                    }
                },
                keyboardOptions = KeyboardOptions(
                    keyboardType = KeyboardType.Password,
                    imeAction = ImeAction.Done
                ),
                keyboardActions = KeyboardActions(onDone = { onToggleConnect() }),
                colors = fieldColors,
                shape = RoundedCornerShape(12.dp),
                modifier = Modifier.fillMaxWidth()
            )

            val displayError = state.inputError ?: state.connection.errorMessage
            if (!displayError.isNullOrBlank()) {
                Text(
                    text = displayError,
                    fontSize = 12.sp,
                    color = SoundShareDanger
                )
            }

            Button(
                onClick = onToggleConnect,
                shape = RoundedCornerShape(14.dp),
                colors = ButtonDefaults.buttonColors(
                    containerColor = if (state.isConnectedOrConnecting) SoundShareDanger else SoundShareAccent,
                    contentColor = if (state.isConnectedOrConnecting) Color.White else SoundShareInk
                ),
                contentPadding = PaddingValues(vertical = 14.dp),
                modifier = Modifier
                    .fillMaxWidth()
                    .height(50.dp)
            ) {
                Text(
                    text = if (state.isConnectedOrConnecting) "Disconnect" else "Unlock & Play",
                    fontSize = 15.sp,
                    fontWeight = FontWeight.SemiBold
                )
            }

            Text(
                text = state.connection.statusText,
                style = MaterialTheme.typography.bodySmall,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}

@Composable
private fun TelemetryCard(state: ListenerUiState) {
    val conn = state.connection
    Card(
        colors = CardDefaults.cardColors(containerColor = SoundShareSurface.copy(alpha = 0.85f)),
        border = BorderStroke(1.dp, SoundShareStroke),
        shape = RoundedCornerShape(20.dp),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier.padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            Text(
                text = "STREAM TELEMETRY",
                style = MaterialTheme.typography.labelSmall
            )
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                TelemetryTile(
                    label = "Packets",
                    value = conn.packetsReceived.toString(),
                    modifier = Modifier.weight(1f)
                )
                TelemetryTile(
                    label = "Format",
                    value = if (conn.sampleRateHz > 0) {
                        val rateLabel = if (conn.sampleRateHz % 1000 == 0) {
                            "${conn.sampleRateHz / 1000} kHz"
                        } else {
                            "${String.format(Locale.US, "%.1f", conn.sampleRateHz / 1000.0)} kHz"
                        }
                        "$rateLabel · ${conn.channels}ch"
                    } else {
                        "—"
                    },
                    modifier = Modifier.weight(1f)
                )
                TelemetryTile(
                    label = "Drops",
                    value = conn.droppedPackets.toString(),
                    modifier = Modifier.weight(1f)
                )
            }
            Text(
                text = "Password is never saved. Tuning settings are stored locally for this device only.",
                fontSize = 11.sp,
                color = SoundShareFaint
            )
        }
    }
}

@Composable
private fun TelemetryTile(
    label: String,
    value: String,
    modifier: Modifier = Modifier
) {
    Surface(
        color = Color(0x0AFFFFFF),
        shape = RoundedCornerShape(12.dp),
        modifier = modifier
    ) {
        Column(modifier = Modifier.padding(horizontal = 10.dp, vertical = 10.dp)) {
            Text(text = label, fontSize = 10.5.sp, color = SoundShareFaint)
            Spacer(modifier = Modifier.height(3.dp))
            Text(
                text = value,
                fontSize = 14.sp,
                fontWeight = FontWeight.SemiBold,
                color = SoundShareText,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}

@Composable
private fun TuningCard(
    state: ListenerUiState,
    onPresetSelected: (AudioPreset) -> Unit,
    onVolumeChanged: (Int) -> Unit,
    onBassChanged: (Float) -> Unit,
    onDialogueChanged: (Float) -> Unit,
    onTrebleChanged: (Float) -> Unit,
    onStereoWidthChanged: (Int) -> Unit,
    onJitterBufferChanged: (Int) -> Unit,
    onNightModeChanged: (Boolean) -> Unit,
    onToggleMute: () -> Unit,
    onResetTuning: () -> Unit
) {
    val tuning = state.tuning
    Card(
        colors = CardDefaults.cardColors(containerColor = SoundShareSurface.copy(alpha = 0.94f)),
        border = BorderStroke(1.dp, SoundShareStroke),
        shape = RoundedCornerShape(20.dp),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier.padding(18.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            Text(
                text = "PERSONAL AUDIO TUNING (THIS DEVICE ONLY)",
                style = MaterialTheme.typography.labelSmall
            )

            // 2 rows x 3 presets
            val presets = AudioPreset.entries
            Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                presets.chunked(3).forEach { rowPresets ->
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        rowPresets.forEach { preset ->
                            FilterChip(
                                selected = tuning.preset == preset,
                                onClick = { onPresetSelected(preset) },
                                label = {
                                    Text(
                                        text = preset.label,
                                        fontSize = 12.sp,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis,
                                        fontWeight = FontWeight.SemiBold
                                    )
                                },
                                colors = FilterChipDefaults.filterChipColors(
                                    containerColor = SoundShareSurfaceVariant,
                                    labelColor = SoundShareDim,
                                    selectedContainerColor = SoundShareAccent.copy(alpha = 0.2f),
                                    selectedLabelColor = SoundShareAccent
                                ),
                                border = FilterChipDefaults.filterChipBorder(
                                    enabled = true,
                                    selected = tuning.preset == preset,
                                    borderColor = Color.Transparent,
                                    selectedBorderColor = SoundShareAccent.copy(alpha = 0.6f)
                                ),
                                modifier = Modifier.weight(1f)
                            )
                        }
                    }
                }
            }

            TuningSliderRow(
                label = "Volume",
                valueText = "${tuning.volumePct}%",
                value = tuning.volumePct.toFloat(),
                range = 0f..150f,
                onValueChange = { onVolumeChanged(it.toInt()) }
            )
            TuningSliderRow(
                label = "Bass (100 Hz)",
                valueText = formatDb(tuning.bassDb),
                value = tuning.bassDb,
                range = -12f..12f,
                onValueChange = { onBassChanged(roundHalf(it)) }
            )
            TuningSliderRow(
                label = "Dialogue (2.2 kHz)",
                valueText = formatDb(tuning.dialogueDb),
                value = tuning.dialogueDb,
                range = -6f..12f,
                onValueChange = { onDialogueChanged(roundHalf(it)) }
            )
            TuningSliderRow(
                label = "Treble (8 kHz)",
                valueText = formatDb(tuning.trebleDb),
                value = tuning.trebleDb,
                range = -12f..12f,
                onValueChange = { onTrebleChanged(roundHalf(it)) }
            )
            TuningSliderRow(
                label = "Stereo Width",
                valueText = "${tuning.stereoWidthPct}%",
                value = tuning.stereoWidthPct.toFloat(),
                range = 0f..200f,
                onValueChange = { onStereoWidthChanged((it / 5f).roundToInt() * 5) }
            )
            TuningSliderRow(
                label = "Sync / Jitter buffer",
                valueText = "${tuning.jitterBufferMs} ms",
                value = tuning.jitterBufferMs.toFloat(),
                range = 30f..450f,
                onValueChange = { onJitterBufferChanged((it / 5f).roundToInt() * 5) }
            )

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                listOf(50 to "Fast", 80 to "Low", 120 to "Smooth", 200 to "Safe").forEach { (ms, label) ->
                    FilterChip(
                        selected = tuning.jitterBufferMs == ms,
                        onClick = { onJitterBufferChanged(ms) },
                        label = {
                            Text(
                                text = "$label $ms",
                                fontSize = 11.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        },
                        colors = FilterChipDefaults.filterChipColors(
                            containerColor = SoundShareSurfaceVariant,
                            labelColor = SoundShareDim,
                            selectedContainerColor = SoundShareAccent.copy(alpha = 0.2f),
                            selectedLabelColor = SoundShareAccent
                        ),
                        border = FilterChipDefaults.filterChipBorder(
                            enabled = true,
                            selected = tuning.jitterBufferMs == ms,
                            borderColor = Color.Transparent,
                            selectedBorderColor = SoundShareAccent.copy(alpha = 0.6f)
                        ),
                        modifier = Modifier.weight(1f)
                    )
                }
            }

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(top = 4.dp),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.SpaceBetween
            ) {
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = "Night mode",
                        fontSize = 13.sp,
                        color = SoundShareText
                    )
                    Text(
                        text = "Compress loud peaks for quiet listening",
                        fontSize = 11.5.sp,
                        color = SoundShareFaint
                    )
                }
                Spacer(modifier = Modifier.width(12.dp))
                Switch(
                    checked = tuning.nightMode,
                    onCheckedChange = onNightModeChanged,
                    colors = SwitchDefaults.colors(
                        checkedThumbColor = SoundShareInk,
                        checkedTrackColor = SoundShareAccent,
                        uncheckedTrackColor = SoundShareSurfaceVariant
                    )
                )
            }

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(top = 6.dp),
                horizontalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                OutlinedButton(
                    onClick = onToggleMute,
                    border = BorderStroke(1.dp, if (tuning.muted) SoundShareDanger else SoundShareStroke),
                    shape = RoundedCornerShape(12.dp),
                    modifier = Modifier
                        .weight(1f)
                        .height(48.dp)
                ) {
                    Icon(
                        imageVector = if (tuning.muted) Icons.Filled.VolumeOff else Icons.Filled.VolumeUp,
                        contentDescription = null,
                        tint = if (tuning.muted) SoundShareDanger else SoundShareText
                    )
                    Spacer(modifier = Modifier.width(6.dp))
                    Text(
                        text = if (tuning.muted) "Unmute" else "Mute",
                        color = if (tuning.muted) SoundShareDanger else SoundShareText
                    )
                }

                OutlinedButton(
                    onClick = onResetTuning,
                    border = BorderStroke(1.dp, SoundShareStroke),
                    shape = RoundedCornerShape(12.dp),
                    modifier = Modifier
                        .weight(1f)
                        .height(48.dp)
                ) {
                    Text(text = "Reset Tuning", color = SoundShareDim)
                }
            }
        }
    }
}

@Composable
private fun TuningSliderRow(
    label: String,
    valueText: String,
    value: Float,
    range: ClosedFloatingPointRange<Float>,
    onValueChange: (Float) -> Unit
) {
    Column(modifier = Modifier.fillMaxWidth()) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(text = label, fontSize = 12.5.sp, color = SoundShareDim)
            Text(
                text = valueText,
                fontSize = 12.sp,
                fontWeight = FontWeight.SemiBold,
                color = SoundShareAccent2
            )
        }
        Slider(
            value = value.coerceIn(range.start, range.endInclusive),
            onValueChange = onValueChange,
            valueRange = range,
            colors = SliderDefaults.colors(
                thumbColor = SoundShareText,
                activeTrackColor = SoundShareAccent,
                inactiveTrackColor = Color(0x1FFFFFFF)
            )
        )
    }
}

private fun formatDb(v: Float): String = when {
    abs(v) < 0.05f -> "0 dB"
    v > 0f -> "+${String.format(Locale.US, "%.1f", v)} dB"
    else -> "${String.format(Locale.US, "%.1f", v)} dB"
}

private fun roundHalf(v: Float): Float = kotlin.math.round(v * 2f) / 2f

@Preview(name = "Phone", device = Devices.PHONE, showBackground = true)
@Preview(name = "Tablet", device = Devices.TABLET, showBackground = true)
@Composable
private fun ListenerScreenPreview() {
    SoundShareTheme {
        ListenerScreen(
            state = ListenerUiState(
                hostInput = "192.168.1.42",
                connection = RelayConnectionSnapshot(
                    phase = ConnectionPhase.LIVE,
                    statusText = "Connected · live audio",
                    packetsReceived = 1024,
                    sampleRateHz = 48000,
                    channels = 2
                )
            ),
            onHostChanged = {},
            onPortChanged = {},
            onPasswordChanged = {},
            onTogglePasswordVisibility = {},
            onToggleConnect = {},
            onPresetSelected = {},
            onVolumeChanged = {},
            onBassChanged = {},
            onDialogueChanged = {},
            onTrebleChanged = {},
            onStereoWidthChanged = {},
            onJitterBufferChanged = {},
            onNightModeChanged = {},
            onToggleMute = {},
            onResetTuning = {}
        )
    }
}
