"""Light entities for each Mystic Light LED area (fan headers, onboard zones...)."""

from __future__ import annotations

from typing import Any

from homeassistant.components.light import (
    ATTR_BRIGHTNESS,
    ATTR_EFFECT,
    ATTR_RGB_COLOR,
    ColorMode,
    LightEntity,
    LightEntityFeature,
)
from homeassistant.core import HomeAssistant
from homeassistant.exceptions import HomeAssistantError
from homeassistant.helpers.device_registry import DeviceInfo
from homeassistant.helpers.entity_platform import AddConfigEntryEntitiesCallback
from homeassistant.helpers.update_coordinator import CoordinatorEntity

from . import MysticLightConfigEntry
from .api import MysticLightError
from .const import (
    BRIDGE_EFFECTS,
    CONF_MAX_POWER,
    DEFAULT_MAX_POWER,
    DOMAIN,
    NO_EFFECT,
    SOLID_STYLES,
    TWO_TONE,
)
from .coordinator import MysticLightCoordinator

OFF = "off"
EFFECT_BY_NAME = {name: effect for effect, name in BRIDGE_EFFECTS.items()}


async def async_setup_entry(
    hass: HomeAssistant,
    entry: MysticLightConfigEntry,
    async_add_entities: AddConfigEntryEntitiesCallback,
) -> None:
    coordinator = entry.runtime_data
    entities: list[LightEntity] = []
    for led_id, led in coordinator.data.items():
        entities.append(MysticLight(coordinator, led_id))
        if _bridge_effects(led):
            entities.append(MysticLightSecondColor(coordinator, led_id))
    async_add_entities(entities)


def _bridge_effects(led: dict[str, Any]) -> list[str]:
    """HA names of the two-colour effects the bridge offers for this LED area."""
    return [BRIDGE_EFFECTS[e] for e in led.get("effects", []) if e in BRIDGE_EFFECTS]


def _running_effect(led: dict[str, Any]) -> str | None:
    """The bridge's two-colour effect currently running, if any."""
    effect = led.get("effect", NO_EFFECT)
    return None if effect == NO_EFFECT else effect


def _normalize(rgb: list[int]) -> tuple[int, int, int] | None:
    """Colour at full brightness (the bridge works with brightness-scaled colours)."""
    peak = max(rgb)
    if not peak:
        return None
    r, g, b = rgb
    return (round(r * 255 / peak), round(g * 255 / peak), round(b * 255 / peak))


class _MysticLightBase(CoordinatorEntity[MysticLightCoordinator], LightEntity):
    """Shared plumbing: LED lookup, power cap and sending to the bridge."""

    _attr_has_entity_name = True
    _attr_color_mode = ColorMode.RGB
    _attr_supported_color_modes = {ColorMode.RGB}

    def __init__(self, coordinator: MysticLightCoordinator, led_id: str) -> None:
        super().__init__(coordinator)
        self._led_id = led_id
        led = coordinator.data[led_id]
        entry_id = coordinator.config_entry.entry_id
        self._attr_device_info = DeviceInfo(
            identifiers={(DOMAIN, f"{entry_id}_{led['type']}")},
            name=led["device_name"] or led["type"],
            manufacturer="MSI",
            model=led["type"],
        )

    @property
    def _led(self) -> dict[str, Any] | None:
        return self.coordinator.data.get(self._led_id)

    @property
    def available(self) -> bool:
        return super().available and self._led is not None

    @property
    def _styles(self) -> list[str]:
        return list(self._led["styles"]) if self._led else []

    @property
    def _area_on(self) -> bool:
        led = self._led
        return bool(led) and led["style"].lower() != OFF and any(led["rgb"])

    def _solid_style(self) -> str | None:
        lower = {s.lower(): s for s in self._styles}
        return next((lower[s.lower()] for s in SOLID_STYLES if s.lower() in lower), None)

    def _apply_power_cap(self, rgb: list[int]) -> list[int]:
        """Scale down colours whose total draw exceeds the configured share of full white."""
        options = self.coordinator.config_entry.options
        limit = 765 * options.get(CONF_MAX_POWER, DEFAULT_MAX_POWER) / 100
        total = sum(rgb)
        if total <= limit:
            return rgb
        return [int(c * limit / total) for c in rgb]

    async def _send(self, payload: dict[str, Any]) -> None:
        payload = {k: v for k, v in payload.items() if v is not None}
        led = self._led
        try:
            new_state = await self.coordinator.api.set_led(led["type"], led["index"], payload)
        except MysticLightError as err:
            raise HomeAssistantError(f"Mystic Light: {err}") from err
        # The bridge echoes the new state; keep the device-level name from the last poll.
        new_state["device_name"] = led["device_name"]
        self.coordinator.data[self._led_id] = new_state
        # Both entities of an LED area read this state.
        self.coordinator.async_update_listeners()


class MysticLight(_MysticLightBase):
    """One LED area. Brightness is applied by scaling the RGB value.

    Effects are MSI's styles plus, when the bridge supports them, its two-colour
    effects; this entity's colour is the first colour of those.
    """

    _attr_supported_features = LightEntityFeature.EFFECT

    def __init__(self, coordinator: MysticLightCoordinator, led_id: str) -> None:
        super().__init__(coordinator, led_id)
        led = coordinator.data[led_id]
        self._attr_unique_id = f"{coordinator.config_entry.entry_id}_{led_id}"
        self._attr_name = led["name"]
        self._last_rgb: tuple[int, int, int] = (255, 255, 255)
        self._last_brightness = 255
        # Two-colour effect the light was turned off with, resumed when turned back on.
        self._last_effect: str | None = None
        # (rgb sent to the bridge, requested rgb, requested brightness): lets us report
        # what the user asked for even when the power cap dimmed the output.
        self._commanded: tuple[tuple[int, ...], tuple[int, ...], int] | None = None

    @property
    def _requested(self) -> tuple[tuple[int, ...], int] | None:
        """Requested colour/brightness if the LED still shows what we last sent."""
        if self._commanded and self._led and tuple(self._led["rgb"]) == self._commanded[0]:
            return self._commanded[1], self._commanded[2]
        return None

    @property
    def is_on(self) -> bool:
        return self._area_on

    @property
    def brightness(self) -> int | None:
        if not self.is_on:
            return None
        requested = self._requested
        return requested[1] if requested else max(self._led["rgb"])

    @property
    def rgb_color(self) -> tuple[int, int, int] | None:
        if not self.is_on:
            return self._last_rgb
        requested = self._requested
        if requested:
            return requested[0]
        return _normalize(self._led["rgb"])

    @property
    def effect_list(self) -> list[str]:
        styles = [s for s in self._styles if s.lower() != OFF]
        return styles + (_bridge_effects(self._led) if self._led else [])

    @property
    def effect(self) -> str | None:
        if not self.is_on:
            return None
        running = _running_effect(self._led)
        return BRIDGE_EFFECTS.get(running, running) if running else self._led["style"]

    async def async_turn_on(self, **kwargs: Any) -> None:
        led = self._led
        rgb = kwargs.get(ATTR_RGB_COLOR) or self.rgb_color or self._last_rgb
        brightness = kwargs.get(ATTR_BRIGHTNESS) or (self.brightness if self.is_on else self._last_brightness)
        output = self._apply_power_cap([round(c * brightness / 255) for c in rgb])
        payload: dict[str, Any] = {"rgb": output}
        effect = kwargs.get(ATTR_EFFECT)
        if effect is None and not self.is_on and self._last_effect:
            effect = self._last_effect
        if effect in EFFECT_BY_NAME:
            payload["effect"] = EFFECT_BY_NAME[effect]
        elif effect is not None:
            payload["style"] = effect
            if _running_effect(led):
                payload["effect"] = NO_EFFECT
        elif _running_effect(led):
            pass  # A colour or brightness change: the bridge applies it to the running effect.
        else:
            solid = self._solid_style()
            if led["style"].lower() == OFF or led["style"] not in self.effect_list:
                payload["style"] = solid
            elif ATTR_RGB_COLOR in kwargs:
                # Picking a colour while on e.g. Rainbow switches to a solid style.
                payload["fallback_style"] = solid
        self._last_rgb, self._last_brightness = tuple(rgb), brightness
        self._commanded = (tuple(output), tuple(rgb), brightness)
        await self._send(payload)

    async def async_turn_off(self, **kwargs: Any) -> None:
        if self.is_on:
            self._last_rgb, self._last_brightness = self.rgb_color, self.brightness
            self._last_effect = self.effect if _running_effect(self._led) else None
        has_off = any(s.lower() == OFF for s in self._styles)
        payload = {"style": next(s for s in self._styles if s.lower() == OFF)} if has_off else {"rgb": [0, 0, 0]}
        await self._send(payload)


class MysticLightSecondColor(_MysticLightBase):
    """Second colour of the bridge's two-colour effects.

    On means two colours (starting the static two-tone if one colour was showing),
    off means back to one colour.
    """

    def __init__(self, coordinator: MysticLightCoordinator, led_id: str) -> None:
        super().__init__(coordinator, led_id)
        led = coordinator.data[led_id]
        self._attr_unique_id = f"{coordinator.config_entry.entry_id}_{led_id}_color2"
        self._attr_name = f"{led['name']} color 2"
        self._last_rgb: tuple[int, int, int] = _normalize(led.get("rgb2", [0, 0, 0])) or (0, 255, 0)
        self._commanded: tuple[tuple[int, ...], tuple[int, ...], int] | None = None

    @property
    def _requested(self) -> tuple[tuple[int, ...], int] | None:
        if self._commanded and self._led and tuple(self._led.get("rgb2", ())) == self._commanded[0]:
            return self._commanded[1], self._commanded[2]
        return None

    @property
    def is_on(self) -> bool:
        return self._area_on and _running_effect(self._led) is not None

    @property
    def brightness(self) -> int | None:
        if not self.is_on:
            return None
        requested = self._requested
        return requested[1] if requested else max(self._led["rgb2"])

    @property
    def rgb_color(self) -> tuple[int, int, int] | None:
        requested = self._requested
        if requested:
            return requested[0]
        rgb2 = self._led.get("rgb2") if self._led else None
        return (_normalize(rgb2) if rgb2 else None) or self._last_rgb

    async def async_turn_on(self, **kwargs: Any) -> None:
        led = self._led
        rgb = kwargs.get(ATTR_RGB_COLOR) or self.rgb_color or self._last_rgb
        brightness = kwargs.get(ATTR_BRIGHTNESS) or self.brightness or 255
        output = self._apply_power_cap([round(c * brightness / 255) for c in rgb])
        payload: dict[str, Any] = {"rgb2": output}
        if not self.is_on:
            # One colour to two: keep the first colour and start the static two-tone.
            payload["effect"] = TWO_TONE
            first = led.get("rgb1") if _running_effect(led) else led["rgb"]
            payload["rgb"] = first if first and any(first) else self._apply_power_cap([255, 0, 0])
        self._last_rgb = tuple(rgb)
        self._commanded = (tuple(output), tuple(rgb), brightness)
        await self._send(payload)

    async def async_turn_off(self, **kwargs: Any) -> None:
        led = self._led
        if not _running_effect(led):
            return
        # Back to one colour: the first colour, solid.
        await self._send({"effect": NO_EFFECT, "style": self._solid_style(), "rgb": led.get("rgb1") or led["rgb"]})
