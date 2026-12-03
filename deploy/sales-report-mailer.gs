/**
 * Bren Raphael's POS: emails the signed Sales Report to the owner.
 * Paste this into a new Apps Script project while signed in as the dedicated Gmail
 * account, set the two values below, then Deploy > New deployment > Web app
 * (Execute as: Me, Who has access: Anyone). See SALES-REPORT-EMAIL.md in api-pos.
 */

// The same long random string as SALES_REPORT_MAILER_SECRET on the server (32+ characters).
const SECRET = 'PASTE-THE-SAME-RANDOM-STRING-AS-SALES_REPORT_MAILER_SECRET';
// The only address this script ever sends to. Must match SALES_REPORT_OWNER_EMAIL.
const OWNER_EMAIL = 'owner@example.com';

function doPost(e) {
  const lock = LockService.getScriptLock();
  let sent = false;
  try {
    const req = JSON.parse(e.postData.contents);
    if (SECRET.length < 32 || req.secret !== SECRET) return reply({ ok: false, code: 'unauthorized' });
    if (String(req.to || '').toLowerCase() !== OWNER_EMAIL.toLowerCase()) return reply({ ok: false, code: 'recipient_mismatch' });
    if (!req.reference || !req.subject || !req.body || !req.fileName || !req.attachment) return reply({ ok: false, code: 'invalid' });

    // One email per submission reference: a repeat gets the first message's id back.
    lock.waitLock(30000);
    const props = PropertiesService.getScriptProperties();
    const key = 'sent:' + req.reference;
    const earlier = props.getProperty(key);
    if (earlier) return reply({ ok: true, id: earlier, repeat: true });
    if (MailApp.getRemainingDailyQuota() < 1) return reply({ ok: false, code: 'quota' });

    const pdf = Utilities.newBlob(Utilities.base64Decode(req.attachment), req.contentType || 'application/pdf', req.fileName);
    const message = GmailApp.createDraft(OWNER_EMAIL, req.subject, req.body, {
      attachments: [pdf],
      name: req.senderName || "Bren Raphael's POS",
    }).send();
    sent = true;
    const id = message.getId();
    props.setProperty(key, id);
    return reply({ ok: true, id: id });
  } catch (err) {
    const text = String((err && err.message) || err).slice(0, 200);
    if (sent) return reply({ ok: false, code: 'uncertain', message: text });
    if (/too many times|limit/i.test(text)) return reply({ ok: false, code: 'quota', message: text });
    return reply({ ok: false, code: 'send_failed', message: text });
  } finally {
    try { lock.releaseLock(); } catch (ignored) {}
  }
}

// Open the web app URL in a browser to check the deployment: it shows {"ok":true,"ready":true}.
function doGet() {
  return reply({ ok: true, ready: SECRET.length >= 32 && OWNER_EMAIL.indexOf('@') > 0 });
}

function reply(answer) {
  return ContentService.createTextOutput(JSON.stringify(answer)).setMimeType(ContentService.MimeType.JSON);
}
