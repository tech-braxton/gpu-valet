# Brief: App

**Worker:** Gemini 4 Neon, high effort. **Branch:** `app`. **Read first:** [SPEC.md](SPEC.md), all of it.

You build what people see: the window, the tray icon, the trial wizard and the user guide. The app runs without administrator
rights and changes nothing itself. It asks the service.

**You may edit:** `src/GpuValet.App`, `src/GpuValet.FakeService`, `tests/App.Tests`, `docs/user`.
**You use but do not edit:** `contracts/`, `src/GpuValet.Contracts`.

## Build

1. **Fake service.** Speaks the real protocol and can play every state, refusal and failure, including a lost connection.
   You develop against this, never against a real GPU. It uses a different pipe name, and it is not in the installer.
2. **Main window.** The state in one sentence, one main button (**Park** or **Bring back**), battery use now and on average,
   and what is in the way, if anything.
3. **First run and trial.** Readiness, what will happen, consent, progress with the time left, result. Consent must say that
   the laptop could freeze, to save work first, how to recover, and that a certificate is trusted for a moment
   during each switch. With Route B, also that it is made on this PC. The continue button is not selected by default.
4. **Apps using the GPU.** A list to choose from. Nothing is ticked at first. Ask each app to close normally, and say that
   unsaved work can be lost before forcing one.
5. **Update flow.** Pause for NVIDIA update, and the offer to park again.
6. **Tray.** State icon, Park, Bring back, Open, Exit. Exiting does not change the GPU, and the app says so if it is parked.
7. **Help.** Recovery steps, the diagnostics preview, and the compatibility report that opens in the browser.
8. **User guide** in `docs/user`: install, trial, daily use, recovery that also works from a phone, uninstall, questions.

## Design

- Its own look. Do not copy OpenBlade, BladeEco, NVIDIA or a laptop maker, and use no NVIDIA logo or green branding.
- Calm and small: one window and few settings. Follow the Windows light or dark theme and high contrast.
- Works with the keyboard and a screen reader, and at 100% to 300% scaling. Never show a state by colour alone.
- Words: *Park*, *Bring back*, *parked*. Not *Eco*, *Hybrid*, *D3cold* or *UMDF*, except in the diagnostics.
- Do not claim more than is known: *Parked, turning off* is not *Off*. Make no promises about hours of battery life.

## Watch out for

- While the trial checks the parked GPU, stop animations and polling, and keep the screen on. The app must not spoil the result.
- Check that the pipe really belongs to the service before sending anything.
- The service can stop or restart at any moment. Reconnect, and never show an old state as the current one.

## Done when

- Tests cover every state and refusal code, and each has its own clear text and a next step.
- CI draws every screen in light, dark and high contrast at 100% and 200%, and keeps the pictures.
- A test confirms that Park cannot start without a passed trial, and the trial cannot start without consent.
- Tests cover a lost connection in each state, and closing the window during a trial.
- Everything can be reached with the keyboard, and every control has a name for screen readers.
- It builds without warnings, and `App.Tests` passes locally and in CI.

## Report

What you built, test results, the pictures, which texts you are unsure about, and what you could not test.
