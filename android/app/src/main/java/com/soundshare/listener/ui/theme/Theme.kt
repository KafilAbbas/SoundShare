package com.soundshare.listener.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp

val SoundShareShell = Color(0xFF0A0D14)
val SoundShareSurface = Color(0xFF121826)
val SoundShareSurfaceVariant = Color(0xFF1A2233)
val SoundShareStroke = Color(0x26FFFFFF)
val SoundShareAccent = Color(0xFF5EEAD4)
val SoundShareAccent2 = Color(0xFF38BDF8)
val SoundShareDanger = Color(0xFFFB7185)
val SoundShareWarn = Color(0xFFFBBF24)
val SoundShareText = Color(0xFFECF2FB)
val SoundShareDim = Color(0xFF94A3B8)
val SoundShareFaint = Color(0xFF64748B)
val SoundShareInk = Color(0xFF05121A)

private val SoundShareDarkScheme = darkColorScheme(
    primary = SoundShareAccent,
    onPrimary = SoundShareInk,
    secondary = SoundShareAccent2,
    onSecondary = SoundShareInk,
    tertiary = SoundShareWarn,
    error = SoundShareDanger,
    onError = Color.White,
    background = SoundShareShell,
    onBackground = SoundShareText,
    surface = SoundShareSurface,
    onSurface = SoundShareText,
    surfaceVariant = SoundShareSurfaceVariant,
    onSurfaceVariant = SoundShareDim,
    outline = SoundShareStroke
)

private val SoundShareTypography = Typography(
    headlineSmall = TextStyle(
        fontSize = 22.sp,
        fontWeight = FontWeight.SemiBold,
        letterSpacing = (-0.3).sp,
        color = SoundShareText
    ),
    titleMedium = TextStyle(
        fontSize = 15.sp,
        fontWeight = FontWeight.SemiBold,
        color = SoundShareText
    ),
    labelSmall = TextStyle(
        fontSize = 11.sp,
        fontWeight = FontWeight.Bold,
        letterSpacing = 0.8.sp,
        color = SoundShareFaint
    ),
    bodyMedium = TextStyle(
        fontSize = 13.sp,
        lineHeight = 19.sp,
        color = SoundShareDim
    ),
    bodySmall = TextStyle(
        fontSize = 12.sp,
        lineHeight = 16.sp,
        color = SoundShareDim
    )
)

@Composable
fun SoundShareTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = SoundShareDarkScheme,
        typography = SoundShareTypography,
        content = content
    )
}
