# Demo prompt: chasing a sales tax bug

Paste into a new chat in the Claude desktop app with the `envorch` tools and Claude in Chrome connected. Start the
VMs first if they're off (`infra/vms.sh start`, about 3 minutes). Takes about 5 minutes.

What's planted: on build 3.14.0, a discounted order shipping to a state that taxes shipping is taxed on the price
before the discount. Acme ships to Texas (8.25%, shipping taxable), so its discounted Texas orders are over-taxed.
Orders with no discount, to states that don't tax shipping, or for exempt customers come out right. Build 3.14.1
fixes it.

```
A customer, Acme Coatings, reports that the sales tax on some of their invoices is too high. They're on build
3.14.0. We think 3.14.1 fixes it. Use the envorch tools and Chrome to investigate like a careful QA tester,
and narrate briefly as you go.

1. Make a test environment for Acme on 3.14.0. Tell me how long it took.
2. Look around the app in Chrome: the Tax rates, Customers and Orders pages. Look at Acme's existing orders and
   check each one's tax by hand (taxable amount x rate, rounded to the cent). Tell me which, if any, are wrong and
   by how much.
3. Work out what the wrong ones have in common (look at discount, ship-to state, whether that state taxes
   shipping, and whether the customer is exempt). Use run_sql to query the tables if that's faster than clicking.
4. Write down your theory, then prove it in Chrome on 3.14.0 by entering new orders through the New order
   form: one that should trigger the bug and two that shouldn't (change one thing at a time). Show the expected
   and actual tax for each.
5. Make a second environment for Acme on 3.14.1 and enter the same orders there. Confirm the bug is fixed and
   the other cases didn't change.
6. Check the fix didn't touch customers who never hit the bug: make an environment for Birch on 3.14.0 and
   explain why Birch's customers can't hit it.
7. Reset the 3.14.1 environment and show the orders you entered are gone, then delete all three environments.

Finish with a short bug report: title, steps to reproduce, expected vs actual (with numbers), which customers are
affected, and whether 3.14.1 fixes it. Note that orders already saved on 3.14.0 keep their wrong tax after
the upgrade.
```

## Full demo with annotated evidence (about 10 to 15 minutes)

```
You're a QA tester for Brewhaha customers. Use the envorch tools to create and manage test environments, and Claude
in Chrome to drive the app. Narrate briefly as you go.

EVIDENCE RULES (for every numbered check below):
- Take a screenshot in Chrome that shows the evidence.
- Annotate it before or after capturing: outline the exact field(s) you checked in green (pass) or red (fail),
  label them with expected vs actual, and add a banner at the top: "CHECK n: PASS" or "CHECK n: FAIL" plus a
  one-line reason. (Injecting a banner and outlines into the page with JavaScript before the screenshot is fine.)
- For checks with no page to show (tool errors, SQL results), quote the tool output as evidence instead.
- Report failures honestly; a FAIL with good evidence is a good result.

THE SCENARIO
Customer Acme Coatings reports that sales tax on some invoices is too high. They're on build 3.14.0; 3.14.1
is supposed to fix it.

CHECKS
1. Speed. List the customers. Create an environment for Acme on 3.14.0 and report how long it took
   (seconds_taken). Pass if under 5 minutes. Screenshot the app's home page.
2. Reproduce. In the 3.14.0 environment, look at the Tax rates, Customers and Orders pages. Check the tax on
   each existing Acme order by hand (taxable amount x rate, rounded to the cent). Screenshot the wrong order,
   marking taxable amount and tax with expected vs actual.
3. Isolate. Work out what the wrong orders have in common (discount? ship-to state? does that state tax shipping?
   exempt customer?). Use run_sql where it's quicker. Then prove the theory by entering three new orders through
   the New order form, changing one thing at a time: one that should trigger the bug, one without a discount, and
   one to a state that doesn't tax shipping. Screenshot each saved order with the verdict.
4. Verify the fix. Create a second Acme environment on 3.14.1, enter the same three orders, and screenshot each.
   Pass if the bug order is now correct and the other two are unchanged. Also screenshot the "fixed" label on the
   Parts page of 3.14.1 next to the same page on 3.14.0.
5. Unaffected customers. Create an environment for Birch on 3.14.0. Explain from its tax rates and customers
   why Birch can't hit the bug, enter a discounted order to prove it, and screenshot.
6. Isolation. With all three environments running, use run_sql in the Acme 3.14.0 environment to try to read
   the Birch environment's parts table. Pass if it's refused (quote the error).
7. Staging data and reset. In the Acme 3.14.1 environment, add a part DEMO-1 with run_sql, screenshot it on
   the Parts page, reset the environment, and screenshot again showing it's gone (and that your test orders are
   gone too).
8. Version check. Try to create an Acme environment with build 3.14.1 but app_build 3.14.0. Pass if it fails
   with a clear version mismatch error (quote it).
9. Clean up. Delete all environments and show list_environments is empty.

FINISH WITH
- A results table: check, PASS/FAIL, one-line evidence, screenshot reference.
- A bug report for the tax issue: title, steps to reproduce, expected vs actual with numbers, affected customers,
  fixed in, and a note that orders already saved on 3.14.0 keep their wrong tax after the upgrade.
```

Answer key: Acme order 1001 is the wrong one (10% discount, Texas). For 10 x ACM-001 + 4 x ACM-002, 10% discount,
40.00 shipping to C100: right tax 21.31; 3.14.0 charges 23.31.

## Shorter version (about 2 minutes)

```
Using envorch and Chrome: make Acme environments on 3.14.0 and 3.14.1. In each, enter a new order for
customer C100 (Lone Star Paint Supply, Texas) with 10 x ACM-001 and 4 x ACM-002, a 10% discount and 40.00
shipping. Compare the tax and total on the two builds, work out by hand which is right, then delete both
environments.
```

The right answer for that order: subtotal 242.50, discount 24.25, taxable 258.25 (218.25 + 40.00 shipping), tax
21.31, total 279.56. Build 3.14.0 shows taxable 282.50, tax 23.31: $2.00 too much.
