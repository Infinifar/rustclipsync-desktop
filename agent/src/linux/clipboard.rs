use crate::runtime::Control;
use rustclipsync_core::{
    adapters::{Clipboard, ClipboardError},
    MAX_TEXT_BYTES,
};
use std::{
    cell::Cell,
    collections::VecDeque,
    io,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};

pub const ORIGIN: &str = "application/x-rustclipsync-v1-";
pub const SENSITIVE: &str = "x-kde-passwordManagerHint";
pub const TEXT_TYPES: &[&str] = &["text/plain;charset=utf-8", "UTF8_STRING", "text/plain"];
#[derive(Default)]
pub struct Observation {
    pub value: Option<(String, bool)>,
    pub marker: Option<String>,
    pub unchanged: bool,
}
#[derive(Default)]
pub struct Cache {
    pending: bool,
    observation: Observation,
    error: bool,
    watching: bool,
    continuity_generation: u64,
}
pub type SharedCache = Arc<Mutex<Cache>>;
pub struct PlatformClipboard {
    cache: SharedCache,
    writer: Writer,
    written: Mutex<VecDeque<String>>,
    auto: Cell<bool>,
}
enum Writer {
    Wayland,
    X11(Arc<Mutex<Option<super::x11::Writer>>>),
}
pub struct Monitor {
    context: Arc<MonitorContext>,
    cache: SharedCache,
    threads: Vec<JoinHandle<()>>,
}
pub(super) struct MonitorContext {
    control: Arc<Control>,
    stopped: AtomicBool,
    cancel: Mutex<Option<wl_clipboard_rs::watch::CancelHandle>>,
}
impl MonitorContext {
    pub(super) fn stopping(&self) -> bool {
        self.stopped.load(Ordering::SeqCst) || self.control.stop.load(Ordering::SeqCst)
    }

    pub(super) fn set_cancel(&self, cancel: wl_clipboard_rs::watch::CancelHandle) {
        if let Ok(mut slot) = self.cancel.lock() {
            if self.stopping() {
                cancel.cancel();
            } else {
                *slot = Some(cancel);
            }
        }
    }

    fn retry(&self, mut run: impl FnMut()) {
        const FIRST_DELAY: Duration = Duration::from_millis(250);
        let mut delay = FIRST_DELAY;
        while !self.stopping() {
            let started = Instant::now();
            run();
            if self.stopping() {
                break;
            }
            if started.elapsed() >= Duration::from_secs(5) {
                delay = FIRST_DELAY;
            }
            thread::park_timeout(delay);
            delay = (delay * 2).min(Duration::from_secs(8));
        }
    }
}
impl Drop for Monitor {
    fn drop(&mut self) {
        self.context.stopped.store(true, Ordering::SeqCst);
        if let Ok(cancel) = self.context.cancel.lock() {
            if let Some(cancel) = cancel.as_ref() {
                cancel.cancel();
            }
        }
        for thread in &self.threads {
            thread.thread().unpark();
        }
        lost(&self.cache, &self.context.control);
    }
}
impl PlatformClipboard {
    pub fn start(control: Arc<Control>) -> io::Result<(Self, Monitor)> {
        let cache = Arc::new(Mutex::new(Cache::default()));
        let wayland = std::env::var_os("WAYLAND_DISPLAY").is_some();
        if !wayland && std::env::var_os("DISPLAY").is_none() {
            return Err(io::Error::other("no Wayland or X11 desktop session"));
        }
        let context = Arc::new(MonitorContext {
            control,
            stopped: AtomicBool::new(false),
            cancel: Mutex::new(None),
        });
        let mut monitor = Monitor {
            context: context.clone(),
            cache: cache.clone(),
            threads: Vec::new(),
        };
        let reader_cache = cache.clone();
        let reader_context = context.clone();
        monitor.threads.push(
            thread::Builder::new()
                .name("clipboard-monitor".into())
                .spawn(move || {
                    reader_context.retry(|| {
                        let _ = if wayland {
                            super::wayland::watch(
                                &reader_cache,
                                &reader_context.control,
                                &reader_context,
                            )
                        } else {
                            super::x11::watch(
                                &reader_cache,
                                &reader_context.control,
                                &reader_context,
                            )
                        };
                        if !reader_context.stopping() {
                            lost(&reader_cache, &reader_context.control);
                        }
                    });
                })?,
        );
        let writer = if wayland {
            Writer::Wayland
        } else {
            let available = Arc::new(Mutex::new(None));
            let writer = available.clone();
            monitor.threads.push(
                thread::Builder::new()
                    .name("clipboard-writer".into())
                    .spawn(move || {
                        context.retry(|| {
                            let _ = super::x11::own(&writer, &context.control, &context);
                        });
                    })?,
            );
            Writer::X11(available)
        };
        Ok((
            Self {
                cache,
                writer,
                written: Mutex::new(VecDeque::new()),
                auto: Cell::new(false),
            },
            monitor,
        ))
    }
    pub fn set_auto_apply_sensitive(&self, enabled: bool) {
        self.auto.set(enabled);
    }
    pub(crate) fn continuity_generation(&self) -> u64 {
        self.cache
            .lock()
            .map_or(0, |cache| cache.continuity_generation)
    }
    pub(crate) fn confirm_available(&self) -> Result<(), ClipboardError> {
        let cache = self.cache.lock().map_err(|_| ClipboardError::Unavailable)?;
        if !cache.watching || cache.pending {
            return Err(ClipboardError::Unavailable);
        }
        Ok(())
    }
    pub(crate) fn confirm_writer_available(&self) -> Result<(), ClipboardError> {
        if let Writer::X11(writer) = &self.writer {
            if writer
                .lock()
                .map_err(|_| ClipboardError::Unavailable)?
                .is_none()
            {
                return Err(ClipboardError::Unavailable);
            }
        }
        Ok(())
    }
    pub fn observe(&self, allow_sensitive: bool) -> Result<Observation, ClipboardError> {
        let mut cache = self.cache.lock().map_err(|_| ClipboardError::Unavailable)?;
        if cache.pending || !cache.watching {
            return Err(ClipboardError::Unavailable);
        }
        if cache.error {
            return Err(ClipboardError::Platform);
        }
        let mut observation = Observation {
            value: cache.observation.value.clone(),
            marker: cache.observation.marker.clone(),
            unchanged: cache.observation.unchanged,
        };
        cache.observation.unchanged = true;
        if let Some(id) = &observation.marker {
            if self
                .written
                .lock()
                .map_err(|_| ClipboardError::Unavailable)?
                .contains(id)
            {
                observation.unchanged = true;
            }
        }
        if !allow_sensitive
            && observation
                .value
                .as_ref()
                .is_some_and(|(_, sensitive)| *sensitive)
        {
            return Err(ClipboardError::Sensitive);
        }
        Ok(observation)
    }
    pub fn copy_saved(&self, text: &str, id: &str, sensitive: bool) -> Result<(), ClipboardError> {
        if text.len() > MAX_TEXT_BYTES {
            return Err(ClipboardError::TooLarge);
        }
        if id.len() != 36 || !id.bytes().all(|c| c.is_ascii_hexdigit() || c == b'-') {
            return Err(ClipboardError::Platform);
        }
        {
            let mut written = self
                .written
                .lock()
                .map_err(|_| ClipboardError::Unavailable)?;
            written.push_back(id.into());
            while written.len() > 64 {
                written.pop_front();
            }
        }
        match &self.writer {
            Writer::Wayland => super::wayland::write(text, id, sensitive),
            Writer::X11(available) => {
                let writer = available
                    .lock()
                    .map_err(|_| ClipboardError::Unavailable)?
                    .clone()
                    .ok_or(ClipboardError::Unavailable)?;
                writer.write(text, id, sensitive)
            }
        }
    }
}
impl Clipboard for PlatformClipboard {
    fn snapshot(&self, allow_sensitive: bool) -> Result<Option<(String, bool)>, ClipboardError> {
        let cache = self.cache.lock().map_err(|_| ClipboardError::Unavailable)?;
        if !cache.watching || cache.pending || cache.error {
            return Err(ClipboardError::Unavailable);
        }
        if !allow_sensitive
            && cache
                .observation
                .value
                .as_ref()
                .is_some_and(|(_, sensitive)| *sensitive)
        {
            return Err(ClipboardError::Sensitive);
        }
        Ok(cache.observation.value.clone())
    }
    fn write(&self, text: &str, id: &str, sensitive: bool) -> Result<(), ClipboardError> {
        if sensitive && !self.auto.get() {
            return Err(ClipboardError::Sensitive);
        }
        self.copy_saved(text, id, sensitive)
    }
}
pub(super) fn begin(cache: &SharedCache, control: &Control, initial: bool) {
    if let Ok(mut cache) = cache.lock() {
        cache.pending = true;
        if !initial {
            control.generation.fetch_add(1, Ordering::SeqCst);
        }
    }
}
pub(super) fn finish(
    cache: &SharedCache,
    control: &Control,
    result: Result<Observation, ClipboardError>,
    initial: bool,
) {
    if let Ok(mut cache) = cache.lock() {
        cache.pending = false;
        cache.watching = true;
        match result {
            Ok(mut o) => {
                o.unchanged |= initial;
                cache.observation = o;
                cache.error = false;
            }
            Err(_) => {
                cache.observation = Observation::default();
                cache.error = true;
            }
        }
    }
    if initial {
        control.recheck_availability();
    } else {
        control.notify();
    }
}

fn lost(cache: &SharedCache, control: &Control) {
    if let Ok(mut cache) = cache.lock() {
        if !cache.watching {
            return;
        }
        cache.watching = false;
        cache.pending = false;
        cache.observation = Observation::default();
        cache.continuity_generation += 1;
        control.generation.fetch_add(1, Ordering::SeqCst);
    }
    control.notify();
}
pub(super) fn marker(types: &[String]) -> Option<String> {
    types
        .iter()
        .find_map(|t| t.strip_prefix(ORIGIN))
        .filter(|id| id.len() == 36 && id.bytes().all(|c| c.is_ascii_hexdigit() || c == b'-'))
        .map(str::to_owned)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::config::Config;

    #[test]
    fn recovered_baseline_is_readable_without_reporting_a_new_copy() {
        let (tx, _rx) = std::sync::mpsc::sync_channel(8);
        let control = Control::new(
            &Config::new("https://example.invalid".into(), "fixture".into()),
            tx,
        );
        let clipboard = PlatformClipboard {
            cache: Arc::new(Mutex::new(Cache::default())),
            writer: Writer::Wayland,
            written: Mutex::new(VecDeque::new()),
            auto: Cell::new(false),
        };
        let selection = |value: &str| {
            Ok(Observation {
                value: Some((value.into(), false)),
                ..Observation::default()
            })
        };

        begin(&clipboard.cache, &control, true);
        finish(&clipboard.cache, &control, selection("before outage"), true);
        assert!(clipboard.observe(true).unwrap().unchanged);
        assert_eq!(control.generation.load(Ordering::SeqCst), 0);
        lost(&clipboard.cache, &control);
        lost(&clipboard.cache, &control);
        assert_eq!(clipboard.continuity_generation(), 1);
        assert!(matches!(
            clipboard.snapshot(true),
            Err(ClipboardError::Unavailable)
        ));

        begin(&clipboard.cache, &control, true);
        finish(
            &clipboard.cache,
            &control,
            selection("changed during outage"),
            true,
        );
        let recovered = clipboard.observe(true).unwrap();
        assert!(recovered.unchanged);
        assert_eq!(recovered.value.unwrap().0, "changed during outage");
        assert_eq!(control.generation.load(Ordering::SeqCst), 1);

        begin(&clipboard.cache, &control, false);
        finish(&clipboard.cache, &control, selection("new copy"), false);
        assert!(!clipboard.observe(true).unwrap().unchanged);
        assert_eq!(control.generation.load(Ordering::SeqCst), 2);
    }
}
