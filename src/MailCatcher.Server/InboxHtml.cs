namespace MailCatcher.Server;

/// <summary>Self-contained inbox page: no external assets, fetches the REST API.</summary>
public static class InboxHtml
{
    public const string Page = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>MailCatcher — Local Inbox</title>
        <style>
          :root { color-scheme: light dark; }
          * { box-sizing: border-box; }
          body { margin: 0; font: 14px/1.5 system-ui, sans-serif; background: #f6f7f9; color: #1a1d21; }
          header { display: flex; align-items: baseline; gap: 12px; padding: 14px 20px;
                   background: #111827; color: #f9fafb; }
          header h1 { font-size: 18px; margin: 0; }
          header span { color: #9ca3af; font-size: 13px; }
          header .right { margin-left: auto; }
          header button { background: #374151; color: #f9fafb; border: 0; border-radius: 6px;
                          padding: 6px 12px; cursor: pointer; }
          main { display: grid; grid-template-columns: minmax(280px, 380px) 1fr; height: calc(100vh - 53px); }
          #list { overflow-y: auto; border-right: 1px solid #d1d5db; background: #fff; }
          .row { padding: 10px 14px; border-bottom: 1px solid #e5e7eb; cursor: pointer; }
          .row:hover { background: #f3f4f6; }
          .row.active { background: #e0e7ff; }
          .row .subj { font-weight: 600; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
          .row .meta { color: #6b7280; font-size: 12px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
          .row .prev { color: #4b5563; font-size: 13px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
          .badge { display: inline-block; background: #dbeafe; color: #1e40af; border-radius: 4px;
                   padding: 0 5px; font-size: 11px; margin-left: 6px; }
          #detail { overflow-y: auto; padding: 18px 24px; background: #fff; }
          #detail h2 { margin: 0 0 4px; font-size: 18px; }
          #detail .headers { color: #4b5563; font-size: 13px; margin-bottom: 12px; }
          #detail pre { white-space: pre-wrap; word-break: break-word; background: #f9fafb;
                        border: 1px solid #e5e7eb; border-radius: 6px; padding: 12px; }
          #detail .actions a, #detail .actions button { margin-right: 10px; }
          .empty { color: #6b7280; padding: 40px 20px; text-align: center; }
          @media (max-width: 700px) { main { grid-template-columns: 1fr; } #detail { display: none; } }
        </style>
        </head>
        <body>
        <header>
          <h1>&#9993; MailCatcher</h1><span>local inbox — nothing leaves this machine</span>
          <span class="right" id="count"></span>
          <button onclick="clearAll()">Clear all</button>
        </header>
        <main>
          <div id="list"><div class="empty">No messages yet.<br>Point your app at SMTP port 1025 and send one.</div></div>
          <div id="detail"><div class="empty">Select a message to read it.</div></div>
        </main>
        <script>
          let selected = null;
          const esc = s => (s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
          async function loadList() {
            const res = await fetch('/api/messages');
            const msgs = await res.json();
            document.getElementById('count').textContent = msgs.length + (msgs.length === 1 ? ' message' : ' messages');
            const list = document.getElementById('list');
            if (!msgs.length) { list.innerHTML = '<div class="empty">No messages yet.<br>Point your app at SMTP port 1025 and send one.</div>'; return; }
            list.innerHTML = msgs.map(m => `
              <div class="row ${m.id === selected ? 'active' : ''}" onclick="show('${m.id}')">
                <div class="subj">${esc(m.subject) || '(no subject)'}${m.attachmentCount ? `<span class="badge">&#128206; ${m.attachmentCount}</span>` : ''}</div>
                <div class="meta">${esc(m.from)} &rarr; ${esc(m.to.join(', '))} &middot; ${new Date(m.receivedAt).toLocaleString()}</div>
                <div class="prev">${esc(m.preview)}</div>
              </div>`).join('');
          }
          async function show(id) {
            selected = id;
            const res = await fetch('/api/messages/' + encodeURIComponent(id));
            if (!res.ok) return;
            const m = await res.json();
            const atts = (m.attachments || []).map(a =>
              `<a href="/api/messages/${encodeURIComponent(id)}/attachments/${a.partIndex}">${esc(a.fileName)}</a> (${a.contentType}, ${a.sizeBytes} bytes, sha256 ${a.sha256.slice(0, 12)}&hellip;)`).join('<br>');
            document.getElementById('detail').innerHTML = `
              <h2>${esc(m.subject) || '(no subject)'}</h2>
              <div class="headers">
                From: ${esc(m.from)}<br>To: ${esc(m.to.join(', '))}${m.cc?.length ? '<br>Cc: ' + esc(m.cc.join(', ')) : ''}<br>
                Received: ${new Date(m.receivedAt).toLocaleString()} &middot; ${m.sizeBytes} bytes
              </div>
              ${atts ? '<div class="actions"><strong>Attachments:</strong><br>' + atts + '</div><br>' : ''}
              <pre>${esc(m.bodyText) || '(no plain-text body)'}</pre>
              <div class="actions"><a href="/api/messages/${encodeURIComponent(id)}/raw">Download raw .eml</a>
              <button onclick="del('${id}')">Delete</button></div>`;
            loadList();
          }
          async function del(id) {
            await fetch('/api/messages/' + encodeURIComponent(id), { method: 'DELETE' });
            selected = null;
            document.getElementById('detail').innerHTML = '<div class="empty">Select a message to read it.</div>';
            loadList();
          }
          async function clearAll() {
            if (!confirm('Delete all captured messages?')) return;
            await fetch('/api/messages', { method: 'DELETE' });
            selected = null;
            document.getElementById('detail').innerHTML = '<div class="empty">Select a message to read it.</div>';
            loadList();
          }
          loadList();
          setInterval(() => { if (!selected) loadList(); }, 5000);
        </script>
        </body>
        </html>
        """;
}
