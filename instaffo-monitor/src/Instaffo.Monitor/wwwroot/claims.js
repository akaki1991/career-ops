"use strict";
for (const time of document.querySelectorAll("time[data-local-time]")) {
  const date = new Date(time.dateTime);
  if (!Number.isNaN(date.valueOf())) {
    time.textContent = new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(date);
    time.title = date.toISOString();
  }
}
for (const button of document.querySelectorAll("button[data-copy-link]")) {
  button.addEventListener("click", async () => {
    const status = document.getElementById("copy-status");
    try {
      await navigator.clipboard.writeText(button.dataset.copyLink);
      button.textContent = "Copied!";
      status.textContent = "Affiliate link copied to clipboard.";
      setTimeout(() => { button.textContent = "Copy link"; }, 2000);
    } catch {
      const field = button.closest(".link-row").querySelector("input.affiliate-url");
      field.focus(); field.select();
      status.textContent = "Automatic copy is unavailable. The exact link is selected; press Ctrl+C or Command+C to copy.";
    }
  });
}
