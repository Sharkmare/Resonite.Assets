from __future__ import annotations

from collections.abc import Iterable
from dataclasses import dataclass


# The .NET "0.###" format: at most that many decimals and no trailing zeros.
def format_decimals(value: float, places: int) -> str:
    text = f"{round(value, places):.{places}f}".rstrip("0").rstrip(".")
    return text if text not in ("", "-0") else "0"


# count is in the unit the conversion documents for that loss name (vertices, primitives, attributes).
@dataclass(frozen=True)
class ConversionLoss:
    name: str
    count: int


class LossRefusedError(Exception):
    def __init__(self, losses: list[ConversionLoss]):
        listed = ", ".join(f"{loss.name} ({loss.count})" for loss in losses)
        super().__init__(f"The output cannot hold everything in the input: {listed}.")
        self.losses = losses


class LossLedger:
    def __init__(self, known_names: Iterable[str], allowed_names: Iterable[str]):
        self._known = set(known_names)
        allowed = set(allowed_names)
        unknown = sorted(allowed - self._known)
        if unknown:
            raise ValueError(f"Unknown loss name: {', '.join(unknown)}. This conversion defines: {', '.join(sorted(self._known))}.")
        self._allowed = allowed
        self._counts: dict[str, int] = {}

    def is_allowed(self, name: str) -> bool:
        return name in self._allowed

    def add(self, name: str, count: int = 1) -> None:
        if name not in self._known:
            raise ValueError(f"Loss '{name}' is not one this conversion defines.")
        if count > 0:
            self._counts[name] = self._counts.get(name, 0) + count

    @property
    def losses(self) -> list[ConversionLoss]:
        return [ConversionLoss(name, self._counts[name]) for name in sorted(self._counts)]

    # Refuses the conversion when any loss was not allowed, so the caller sees every loss either way.
    def require_allowed(self) -> list[ConversionLoss]:
        losses = self.losses
        if any(loss.name not in self._allowed for loss in losses):
            raise LossRefusedError(losses)
        return losses
