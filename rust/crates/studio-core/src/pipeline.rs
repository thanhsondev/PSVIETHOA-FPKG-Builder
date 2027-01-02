//! Chạy song song: từng mục rời nhau, hoặc nhiều luồng làm nhưng kết quả ra đúng thứ tự.

use std::{
    sync::{
        Mutex, PoisonError,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
    thread,
    time::Duration,
};

use crossbeam_channel::{Receiver, RecvTimeoutError, Sender, unbounded};

use crate::{Error, Result, job::CancelToken};

pub const MAX_THREADS: usize = 32;
/// Số khe đệm mỗi luồng: một đang làm, hai chờ ghi.
const SLOTS_PER_THREAD: usize = 3;
const CANCEL_POLL: Duration = Duration::from_millis(100);

/// 0 = theo số luồng của máy.
#[must_use]
pub fn thread_count(wanted: usize) -> usize {
    let n = if wanted > 0 { wanted } else { thread::available_parallelism().map_or(1, usize::from) };
    n.clamp(1, MAX_THREADS)
}

/// Gọi `work` cho từng mục trên nhiều luồng, không cần thứ tự. Lỗi đầu tiên dừng phần còn lại.
pub fn for_each<I, S>(items: &[I], threads: usize, cancel: &CancelToken, state: impl Fn() -> Result<S> + Sync, work: impl Fn(&mut S, &I) -> Result<()> + Sync) -> Result<()>
where
    I: Sync,
{
    let next = AtomicUsize::new(0);
    let failed = Mutex::new(None::<Error>);
    let stop = AtomicBool::new(false);
    thread::scope(|scope| {
        for _ in 0..threads.clamp(1, items.len().max(1)) {
            scope.spawn(|| {
                let run = || -> Result<()> {
                    let mut st = state()?;
                    while !stop.load(Ordering::Relaxed) {
                        let Some(item) = items.get(next.fetch_add(1, Ordering::Relaxed)) else { break };
                        cancel.check()?;
                        work(&mut st, item)?;
                    }
                    Ok(())
                };
                if let Err(e) = run() {
                    stop.store(true, Ordering::Relaxed);
                    failed.lock().unwrap_or_else(PoisonError::into_inner).get_or_insert(e);
                }
            });
        }
    });
    failed.into_inner().unwrap_or_else(PoisonError::into_inner).map_or(Ok(()), Err)
}

/// Báo cho bên ghi biết nếu luồng làm việc panic, để nó không chờ mãi một mục không bao giờ tới.
struct PanicGuard<'a, T>(&'a Sender<(usize, Result<T>)>);

impl<T> Drop for PanicGuard<'_, T> {
    fn drop(&mut self) {
        if thread::panicking() {
            let _ = self.0.send((0, Err(Error::Internal("một luồng xử lý bị dừng đột ngột"))));
        }
    }
}

/// Làm `total` mục: `work` chạy song song, `sink` chạy trên luồng gọi và nhận kết quả đúng thứ tự 0, 1, 2…
///
/// Bộ nhớ có trần: chỉ có `threads × 3` khe, khe xong việc quay lại cho luồng khác. Luồng lấy khe trước rồi mới
/// nhận số thứ tự, nên mục nhỏ nhất chưa ghi luôn đang có khe và không thể kẹt.
pub fn ordered<S, T: Send>(
    total: usize,
    threads: usize,
    cancel: &CancelToken,
    state: impl Fn() -> Result<S> + Sync,
    slot: impl Fn() -> T,
    work: impl Fn(&mut S, usize, &mut T) -> Result<()> + Sync,
    sink: impl FnMut(usize, &mut T) -> Result<()>,
) -> Result<()> {
    if total == 0 {
        return Ok(());
    }
    let threads = threads.clamp(1, total);
    let slots = (threads * SLOTS_PER_THREAD).min(total);
    let (free_tx, free_rx) = unbounded::<T>();
    let (done_tx, done_rx) = unbounded::<(usize, Result<T>)>();
    for _ in 0..slots {
        // Bên nhận còn sống ngay dưới đây.
        let _ = free_tx.send(slot());
    }
    let next = AtomicUsize::new(0);
    let stop = AtomicBool::new(false);
    thread::scope(|scope| {
        for _ in 0..threads {
            let (free_rx, done_tx) = (free_rx.clone(), done_tx.clone());
            let (next, stop, state, work) = (&next, &stop, &state, &work);
            scope.spawn(move || {
                let guard = PanicGuard(&done_tx);
                let mut st = match state() {
                    Ok(st) => st,
                    Err(e) => {
                        let _ = guard.0.send((0, Err(e)));
                        return;
                    }
                };
                while let Ok(mut slot) = free_rx.recv() {
                    if stop.load(Ordering::Relaxed) || cancel.is_cancelled() {
                        break;
                    }
                    let i = next.fetch_add(1, Ordering::Relaxed);
                    if i >= total {
                        break;
                    }
                    let result = work(&mut st, i, &mut slot).map(|()| slot);
                    let failed = result.is_err();
                    if guard.0.send((i, result)).is_err() || failed {
                        break;
                    }
                }
            });
        }
        drop((done_tx, free_rx));
        let result = drain(total, slots, cancel, &done_rx, &free_tx, sink);
        stop.store(true, Ordering::Relaxed);
        drop(free_tx); // luồng đang chờ khe thoát ra
        result
    })
}

fn drain<T>(
    total: usize,
    slots: usize,
    cancel: &CancelToken,
    done: &Receiver<(usize, Result<T>)>,
    free: &Sender<T>,
    mut sink: impl FnMut(usize, &mut T) -> Result<()>,
) -> Result<()> {
    // Vòng chờ: mục `i` nằm ở ô `i % slots`; không bao giờ đụng nhau vì chỉ có `slots` mục đang mở.
    let mut waiting: Vec<Option<T>> = std::iter::repeat_with(|| None).take(slots).collect();
    let mut at = 0;
    while at < total {
        let (i, result) = match done.recv_timeout(CANCEL_POLL) {
            Ok(r) => r,
            Err(RecvTimeoutError::Timeout) => {
                cancel.check()?;
                continue;
            }
            Err(RecvTimeoutError::Disconnected) => {
                cancel.check()?;
                return Err(Error::Internal("các luồng xử lý dừng sớm"));
            }
        };
        cancel.check()?;
        waiting[i % slots] = Some(result?);
        while let Some(mut ready) = waiting[at % slots].take() {
            sink(at, &mut ready)?;
            at += 1;
            let _ = free.send(ready); // luồng đã thoát hết thì khe không cần nữa
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn run(total: usize, threads: usize, cancel: &CancelToken, work: impl Fn(usize) -> Result<usize> + Sync) -> Result<Vec<usize>> {
        let mut out = Vec::new();
        ordered(
            total,
            threads,
            cancel,
            || Ok(()),
            || 0usize,
            |(), i, slot| {
                *slot = work(i)?;
                Ok(())
            },
            |i, slot| {
                assert_eq!(out.len(), i);
                out.push(*slot);
                Ok(())
            },
        )?;
        Ok(out)
    }

    #[test]
    fn results_come_out_in_order_when_early_items_are_slow() {
        let got = run(500, 8, &CancelToken::new(), |i| {
            if i % 7 == 0 {
                thread::sleep(Duration::from_micros(300));
            }
            Ok(i * i)
        });
        assert_eq!(got.expect("chạy"), (0..500).map(|i| i * i).collect::<Vec<_>>());
    }

    #[test]
    fn worker_error_stops_the_run() {
        let got = run(10_000, 8, &CancelToken::new(), |i| if i == 37 { Err(Error::invalid("hỏng")) } else { Ok(i) });
        assert_eq!(got.expect_err("phải lỗi").to_string(), "hỏng");
    }

    #[test]
    fn sink_error_does_not_hang() {
        let r = ordered(1000, 4, &CancelToken::new(), || Ok(()), || (), |(), _, ()| Ok(()), |i, ()| if i == 5 { Err(Error::invalid("đầy ổ")) } else { Ok(()) });
        assert!(r.is_err());
    }

    #[test]
    fn cancel_is_reported_as_cancelled() {
        let cancel = CancelToken::new();
        let got = run(100_000, 4, &cancel, |i| {
            if i == 50 {
                cancel.cancel();
            }
            Ok(i)
        });
        assert!(got.expect_err("phải huỷ").is_cancelled());
    }

    #[test]
    #[should_panic(expected = "scoped thread panicked")]
    fn worker_panic_surfaces_instead_of_hanging() {
        let _ = run(1000, 4, &CancelToken::new(), |i| {
            assert_ne!(i, 20, "cố ý");
            Ok(i)
        });
    }

    #[test]
    fn for_each_visits_everything_once() {
        let items: Vec<usize> = (0..1000).collect();
        let sum = AtomicUsize::new(0);
        for_each(
            &items,
            8,
            &CancelToken::new(),
            || Ok(()),
            |(), i| {
                sum.fetch_add(*i, Ordering::Relaxed);
                Ok(())
            },
        )
        .expect("chạy");
        assert_eq!(sum.into_inner(), 499_500);
    }
}
