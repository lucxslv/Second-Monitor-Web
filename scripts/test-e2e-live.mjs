// Node.js 24 has native global WebSocket

async function main() {
  console.log('Testing SecondMonitor.Agent published distribution...');
  
  // 1. Wait for server to be up
  let health = null;
  for (let i = 0; i < 20; i++) {
    try {
      const res = await fetch('http://localhost:5000/api/health');
      if (res.ok) {
        health = await res.json();
        break;
      }
    } catch {}
    await new Promise(r => setTimeout(r, 500));
  }

  if (!health) {
    console.error('Agent did not respond on http://localhost:5000/api/health');
    process.exit(1);
  }

  console.log('Health check:', JSON.stringify(health, null, 2));

  // 2. Test static web client
  const indexRes = await fetch('http://localhost:5000/');
  console.log('Static web client root HTTP status:', indexRes.status);
  const html = await indexRes.text();
  console.log('Static web client title snippet:', html.slice(0, 200).replace(/\r?\n/g, ' '));

  // 3. Get PIN
  const pinRes = await fetch('http://localhost:5000/api/pin');
  const pinData = await pinRes.json();
  console.log('Active PIN:', pinData.pin);

  // 4. Connect WebSocket
  const ws = new WebSocket('ws://localhost:5000/ws/signaling');
  
  await new Promise((resolve, reject) => {
    ws.addEventListener('open', resolve);
    ws.addEventListener('error', reject);
  });

  console.log('WebSocket connected.');

  // 5. Authenticate
  ws.send(JSON.stringify({
    type: 'auth_request',
    pin: pinData.pin,
    clientName: 'Chromebook-Test'
  }));

  const authResponse = await new Promise((resolve) => {
    function handler(event) {
      const msg = JSON.parse(event.data.toString());
      if (msg.type === 'auth_response') {
        ws.removeEventListener('message', handler);
        resolve(msg);
      }
    }
    ws.addEventListener('message', handler);
  });

  console.log('Auth response:');
  console.log('  success:', authResponse.success);
  console.log('  virtualDisplaySupported:', authResponse.virtualDisplaySupported);
  console.log('  virtualDisplayDriverName:', authResponse.virtualDisplayDriverName);
  console.log('  displays:', authResponse.displays);

  // 6. Start Session with virtual display
  ws.send(JSON.stringify({
    type: 'start_session',
    sessionToken: authResponse.sessionToken,
    useVirtualDisplay: true,
    virtualDisplayPlacement: 'Right',
    displayIndex: 0,
    width: 1366,
    height: 768,
    fps: 60
  }));

  const offerResponse = await new Promise((resolve) => {
    function handler(event) {
      const msg = JSON.parse(event.data.toString());
      if (msg.type === 'webrtc_offer') {
        ws.removeEventListener('message', handler);
        resolve(msg);
      }
    }
    ws.addEventListener('message', handler);
  });

  console.log('\nOffer response:');
  console.log('  virtualDisplayActive:', offerResponse.virtualDisplayActive);
  console.log('  activeDisplayIndex:', offerResponse.activeDisplayIndex);
  console.log('  virtualDisplayStatusMessage:', offerResponse.virtualDisplayStatusMessage);
  console.log('  SDP length:', offerResponse.sdp?.length);

  // 7. Cleanup
  ws.send(JSON.stringify({
    type: 'session_end',
    sessionToken: authResponse.sessionToken
  }));

  await new Promise(r => setTimeout(r, 1000));
  ws.close();
  console.log('\nSUCCESS! E2E verification completed cleanly.');
  process.exit(0);
}

main().catch(err => {
  console.error('Test error:', err);
  process.exit(1);
});
