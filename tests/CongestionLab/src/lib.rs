use goog_cc::{GoogCcConfig, GoogCcNetworkController, network_control::*, transport::*, units::*};
use std::collections::VecDeque;

pub struct Lab {
    cc: GoogCcNetworkController,
    sent: VecDeque<SentPacket>,
    ack: Vec<PacketResult>,
    probes: VecDeque<ProbeClusterConfig>,
    rate: i64,
    flight: i64,
}

impl Lab {
    fn apply(&mut self, update: NetworkControlUpdate) {
        if let Some(t) = update.target_rate {
            self.rate = t.target_rate.bps();
        }
        self.probes.extend(update.probe_cluster_configs);
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn create() -> *mut Lab {
    let config = NetworkControllerConfig {
        constraints: TargetRateConstraints {
            at_time: Timestamp::zero(),
            min_data_rate: Some(DataRate::from_bits_per_sec(250000)),
            max_data_rate: Some(DataRate::from_bits_per_sec(4000000)),
            starting_rate: Some(DataRate::from_bits_per_sec(1500000)),
        },
        ..Default::default()
    };
    let mut lab = Lab {
        cc: GoogCcNetworkController::new(
            config,
            GoogCcConfig {
                feedback_only: true,
            },
        ),
        rate: 1500000,
        sent: VecDeque::new(),
        ack: vec![],
        probes: VecDeque::new(),
        flight: 0,
    };
    let u = lab.cc.on_network_availability(NetworkAvailability {
        at_time: Timestamp::zero(),
        network_available: true,
    });
    lab.apply(u);
    Box::into_raw(Box::new(lab))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn destroy(p: *mut Lab) {
    drop(unsafe { Box::from_raw(p) });
}

#[unsafe(no_mangle)]
pub extern "C" fn tick(l: &mut Lab, now: i64) -> i64 {
    let at_time = Timestamp::from_micros(now);
    if l.ack.iter().any(|p| p.is_received()) {
        let u =
            l.cc.on_transport_packets_feedback(TransportPacketsFeedback {
                feedback_time: at_time,
                data_in_flight: DataSize::from_bytes(l.flight),
                packet_feedbacks: std::mem::take(&mut l.ack),
                ..Default::default()
            });
        l.apply(u);
    }
    let u = l.cc.on_process_interval(ProcessInterval {
        at_time,
        ..Default::default()
    });
    l.apply(u);
    l.rate
}

#[unsafe(no_mangle)]
pub extern "C" fn send_packet(l: &mut Lab, now: i64, size: i64, seq: i64, probing: bool) {
    l.flight += size;
    let mut p = SentPacket {
        send_time: Timestamp::from_micros(now),
        size: DataSize::from_bytes(size),
        sequence_number: seq,
        data_in_flight: DataSize::from_bytes(l.flight),
        ..Default::default()
    };
    if probing {
        let c = l.probes.front().unwrap();
        p.pacing_info = PacedPacketInfo {
            probe_cluster_id: c.id,
            probe_cluster_min_probes: c.target_probe_count as i64,
            probe_cluster_min_bytes: (c.target_data_rate * c.target_duration).bytes(),
            send_bitrate: c.target_data_rate,
            ..Default::default()
        };
    }
    l.sent.push_back(p);
    let u = l.cc.on_sent_packet(p);
    l.apply(u);
}

#[unsafe(no_mangle)]
pub extern "C" fn probe(l: &mut Lab, done: bool) -> i64 {
    if done {
        l.probes.pop_front();
    }
    l.probes.front().map_or(0, |p| p.target_data_rate.bps())
}

#[unsafe(no_mangle)]
pub extern "C" fn ack(l: &mut Lab, arrival: i64) {
    let p = l.sent.pop_front().unwrap();
    l.flight -= p.size.bytes();
    l.ack.push(PacketResult {
        sent_packet: p,
        receive_time: if arrival < 0 {
            Timestamp::plus_infinity()
        } else {
            Timestamp::from_micros(arrival)
        },
        ..Default::default()
    });
}
